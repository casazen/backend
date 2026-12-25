using System.Security.Claims;
using Casazen.Web.Agents.Support;
using Microsoft.EntityFrameworkCore;
using Casazen.Infrastructure.Data;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Octorate;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.Alloggiati;
using Casazen.Web.Infrastructure;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Controllers;

/// <summary>
/// Alloggiati Web communications of the host's bookings (art. 109 TULPS). CasaZen does not transmit to the
/// Questura: the host sends each schedina on the portal, from the per-guest summary or by uploading the record file
/// (<c>record-file</c>, CO-13), and declares it with <c>mark-sent-manually</c> (CO-11, decision D6). Since CO-12 every
/// guest of the stay is registered (<c>stay-guests</c>): one line per guest, a head of family or group before its members.
/// </summary>
/// <remarks>
/// Booking-scoped actions use the TN-3 resource authorization (<see cref="BookingOperations"/> on the booking's
/// property): a booking of another org answers 404, one of the same org the caller may not act on answers 403.
/// </remarks>
[ApiController]
[Route("api/alloggiati")]
[Authorize(Policy = CasazenPolicies.BookingRead)]
public class AlloggiatiController(
    IAlloggiatiWebService alloggiatiWebService,
    IBookingService bookingService,
    IPropertyAuthorizationService propertyAuthorizationService,
    IHostResourceLookup hostResources,
    IAuthorizationService authorizationService,
    IStayGuestService stayGuestService,
    IAlloggiatiCodeTableService codeTableService,
    IAlloggiatiReportScheduler alloggiatiReportScheduler,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    IStringLocalizer<SharedResources> localizer,
    ILogger<AlloggiatiController> logger,
    IComplianceStatusService complianceStatus,
    ICheckInOctorateSyncService octorateSync, IDirectAlloggiatiRoute? directRoute = null, AppDbContext? directDb = null,
    IDirectAlloggiatiSender? directSender = null) : ControllerBase
{
    public const string TransmissionUnavailableCode = "alloggiati_transmission_unavailable";

    /// <summary>Code of a retry of the write of the guests while another send of the stay is running (409).</summary>
    public const string WriteInProgressCode = "alloggiati_write_in_progress";

    public const string CodeListUnknownCode = "alloggiati_code_list_unknown";

    public const int CodeSearchLimit = 20;

    [HttpGet("summary")]
    public async Task<ActionResult<IEnumerable<AlloggiatiSummaryDto>>> GetSummary([FromQuery] Guid? propertyId)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        if (await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, HttpContext.RequestAborted) is not { } scope)
            return Forbid();

        if (propertyId.HasValue && !await CanAccessPropertyAsync(propertyId.Value))
            return Forbid();

        var summaries = await alloggiatiWebService.GetSummaryAsync(scope, propertyId);
        var ready = directSender is null
            ? new HashSet<Guid>()
            : await directSender.ReadyAsync(
                scope.OrgId,
                summaries.Where(s => s.Status == AlloggiatiWebStatus.DaInviareManualmente).Select(s => s.BookingId).ToList(),
                HttpContext.RequestAborted);
        return Ok(summaries.Select(s => MapSummary(s, ready.Contains(s.BookingId))));
    }

    /// <summary>The register of the communications of the arrivals in the period (both days included, at most 24 months) as a CSV: no document or birth data.</summary>
    [HttpGet("register/export")]
    [RecordsExport("guestRegister")]
    [FeatureGate(FeatureFlags.ComplianceWorkbench)]
    public async Task<IActionResult> ExportRegister(
        [FromQuery(Name = "from")] DateOnly? fromDay, [FromQuery(Name = "to")] DateOnly? toDay, [FromQuery] Guid? propertyId)
    {
        if (this.CheckPeriod(fromDay, toDay, out var from, out var to) is { } periodProblem)
            return periodProblem;
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();
        if (await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, HttpContext.RequestAborted) is not { } scope)
            return Forbid();
        if (propertyId.HasValue && !await CanAccessPropertyAsync(propertyId.Value))
            return Forbid();

        var rows = (await alloggiatiWebService.GetSummaryAsync(scope, propertyId))
            .Select(s => (Info: s, Arrival: Casazen.Core.Utilities.RomeCalendar.DateInRome(s.CheckInDate)))
            .Where(r => r.Arrival >= from && r.Arrival <= to)
            .Select(r => (IReadOnlyList<object?>)
            [
                r.Arrival, r.Info.BookingCode, r.Info.GuestName, r.Info.PropertyName, r.Info.GuestCount,
                localizer[$"AlloggiatiRegisterStatus{r.Info.Status}"].Value,
                Casazen.Core.Utilities.RomeCalendar.DateInRome(r.Info.DeadlineAt),
                r.Info.SentAt is { } sent ? Casazen.Core.Utilities.RomeCalendar.DateInRome(sent) : null,
            ]);
        IReadOnlyList<object?> header =
        [
            .. new[] { "Arrival", "Booking", "Guest", "Property", "Cards", "Status", "Deadline", "SentOn" }
                .Select(column => localizer[$"AlloggiatiRegister{column}"].Value),
        ];
        Response.Headers.CacheControl = "private, no-store";
        return File(Casazen.Core.Utilities.CsvWriter.Write(rows.Prepend(header)), "text/csv", $"registro-alloggiati-{from:yyyy-MM-dd}-{to:yyyy-MM-dd}.csv");
    }

    /// <summary>
    /// The status of the communication of a stay. For a stay whose sender is the channel manager it knows where the guests are on Octorate (E20/F01/US01/T02):
    /// <c>EntrustedToChannelManager</c> (yellow, never «to send manually») once every guest is on it, <c>ChannelManagerWriteFailed</c> when one could not be
    /// written, with the sender, the state of each guest by position (state, error code, attempts, last attempt), the receipt coverage, the light of the cockpit
    /// and the action <c>RetryOctorateWrite</c> when asking again can mend a failed write. A booking of another org, or one outside the caller's reach, answers 404.
    /// </summary>
    [HttpGet("{bookingId:guid}/status")]
    public async Task<ActionResult<AlloggiatiStatusDto>> GetStatus(Guid bookingId)
    {
        var (booking, denied) = await AuthorizeBookingAsync(bookingId, BookingOperations.Read);
        if (denied is not null) return denied;
        var status = await alloggiatiWebService.GetStatusAsync(bookingId);
        var dto = AlloggiatiStatusDto.From(status, await GetStayStatusAsync(bookingId));
        if (directRoute != null && directDb != null && booking != null)
        {
            var ct = HttpContext.RequestAborted;
            var cutoff = await directRoute.EffectiveFromAsync(booking.OrgId, booking.PropertyId, ct);
            var attempt = await directDb.AlloggiatiSendAttempts.AsNoTracking()
                .Where(a => a.OrgId == booking.OrgId && a.BookingId == booking.Id && a.Mode == AlloggiatiMode.Live)
                .OrderByDescending(a => a.ReservedAt).Select(a => new { a.Status, a.ReceiptId, a.GuestsJson }).FirstOrDefaultAsync(ct);
            dto.DirectSubmission = attempt != null || (cutoff.HasValue && Casazen.Core.Utilities.RomeCalendar.DateInRome(booking.CheckInDate) >= cutoff);
            dto.DirectAttempt = attempt?.Status.ToString();
            if (attempt?.GuestsJson is { } guests)
            {
                using var json = System.Text.Json.JsonDocument.Parse(guests);
                dto.DirectGuests = json.RootElement.EnumerateArray()
                    .Where(g => g.TryGetProperty("position", out _) && g.TryGetProperty("outcome", out _))
                    .Select(g => new DirectGuestOutcomeDto(g.GetProperty("position").GetInt32(), g.GetProperty("outcome").GetString() ?? "pending"))
                    .Where(g => g.Outcome is "validated" or "accepted" or "rejected" or "pending").ToArray();
            }
            dto.CanDownloadDirectReceipt = (attempt?.ReceiptId != null || await ReceiptOfDayAsync(directDb, booking, ct) != null) &&
                (await hostScopeResolver.ResolveHostScopeAsync(User, booking.OrgId, ct))?.IsOrgWide == true;
        }
        return Ok(dto);
    }

    // Whoever sent the guests, the portal has one receipt for the account of the property and the day.
    private static async Task<AlloggiatiReceipt?> ReceiptOfDayAsync(AppDbContext db, Booking booking, CancellationToken ct)
    {
        var days = AlloggiatiReceiptDays.Of(booking.CheckInDate).Select(day => day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)).ToList();
        return await (from c in db.PropertyQuesturaCredentials
                      join r in db.AlloggiatiReceipts on c.AccountKey equals r.AccountKey
                      where c.PropertyId == booking.PropertyId && c.OrgId == booking.OrgId && r.OrgId == c.OrgId &&
                          r.Mode == AlloggiatiMode.Live && days.Contains(r.ReceiptDate)
                      orderby r.ReceiptDate
                      select r).AsNoTracking().FirstOrDefaultAsync(ct);
    }

    [HttpGet("{bookingId:guid}/direct-receipt")]
    public async Task<IActionResult> DirectReceipt(Guid bookingId, [FromServices] AppDbContext db, [FromServices] IFileStorage storage)
    {
        var (booking, denied) = await AuthorizeBookingAsync(bookingId, BookingOperations.Read);
        if (denied != null) return denied;
        var ct = HttpContext.RequestAborted;
        if ((await hostScopeResolver.ResolveHostScopeAsync(User, booking!.OrgId, ct))?.IsOrgWide != true) return Forbid();
        var receipt = await (from a in db.AlloggiatiSendAttempts
                             join r in db.AlloggiatiReceipts on a.ReceiptId equals r.Id
                             where a.BookingId == bookingId && a.OrgId == booking.OrgId && r.OrgId == a.OrgId &&
                                 r.AccountKey == a.AccountKey && a.Mode == AlloggiatiMode.Live && r.Mode == AlloggiatiMode.Live
                             select r).AsNoTracking().FirstOrDefaultAsync(ct)
            ?? await ReceiptOfDayAsync(db, booking, ct);
        if (receipt == null) return NotFound();
        var stream = await storage.OpenReadAsync(StorageBucket.Private, receipt.StorageKey, ct);
        if (stream == null) return NotFound();
        Response.Headers.CacheControl = "private, no-store";
        return File(stream, "application/pdf", $"alloggiati-{receipt.ReceiptDate:yyyy-MM-dd}.pdf");
    }

    /// <summary>
    /// The host asks to try again to write the guests of the stay to the channel manager (the action <c>RetryOctorateWrite</c> of the status): the guests whose
    /// write failed or was left pending are sent again, attempts used up included, and the status is answered as it is afterwards, with what the retry did
    /// (<c>retry</c>: the outcome and, when nothing was tried, why). A guest held back for a place Octorate does not know is not retried: the host corrects
    /// the guest, which sends it. Needs <c>alloggiati.submit</c> on the booking. Another send of the stay is running: nothing was tried, 409
    /// <c>alloggiati_write_in_progress</c>, and the host asks again in a moment.
    /// </summary>
    /// <response code="200">The status of the stay and what the retry did.</response>
    /// <response code="403">The caller may not submit the Alloggiati data of the booking.</response>
    /// <response code="404">No such booking in the caller's org.</response>
    /// <response code="409"><c>alloggiati_write_in_progress</c>: another send of the guests of the stay is running.</response>
    [HttpPost("{bookingId:guid}/retry-octorate-write")]
    [Authorize(Policy = CasazenPolicies.AlloggiatiSubmit)]
    [ProducesResponseType(typeof(AlloggiatiStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AlloggiatiStatusDto>> RetryOctorateWrite(Guid bookingId)
    {
        var (_, denied) = await AuthorizeBookingAsync(bookingId, AlloggiatiOperations.Submit);
        if (denied is not null)
            return denied;

        var result = await octorateSync.RetryGuestsNowAsync(bookingId, HttpContext.RequestAborted);
        logger.LogInformation(
            "User {UserId} asked to try again the write of the guests of booking {BookingId} to the channel manager: {State} {Reason}",
            User.GetUserId(), bookingId, result.State, result.Reason);

        if (result.Reason == CheckInOctorateSyncService.ReasonSendInProgress)
            return this.ApiProblem(StatusCodes.Status409Conflict, WriteInProgressCode, "AlloggiatiChannelManagerWriteInProgress");

        var status = await alloggiatiWebService.GetStatusAsync(bookingId);
        var dto = AlloggiatiStatusDto.From(status, await GetStayStatusAsync(bookingId));
        dto.Retry = AlloggiatiRetryResultDto.From(result);
        return Ok(dto);
    }

    /// <summary>
    /// Per-guest data to copy on the Alloggiati Web portal: one row per guest of the stay in record order, with the
    /// fields still missing and the official codes still to complete. Contains the identity documents: host of the
    /// booking only.
    /// </summary>
    [HttpGet("{bookingId:guid}/guest-summary")]
    public async Task<ActionResult<AlloggiatiGuestSummaryDto>> GetGuestSummary(Guid bookingId)
    {
        var (_, denied) = await AuthorizeBookingAsync(bookingId, BookingOperations.Read);
        if (denied is not null)
            return denied;

        var summary = await alloggiatiWebService.GetGuestSummaryAsync(bookingId);
        return Ok(AlloggiatiGuestSummaryDto.From(summary));
    }

    /// <summary>
    /// The record file to upload on the Alloggiati Web portal, menu "File" (CO-13): one 168-character line per guest of
    /// the stay, UTF-8, CR+LF. Built on every request from the data and the official codes, never stored: it holds the
    /// identity documents, so it needs <c>guest.read</c> like the full document numbers, the booking must be of the
    /// caller's org (another org's booking answers 404) and it is never cached. Every download is logged with the user and
    /// the booking, never with the data. Downloading is not sending: no status changes, nothing is transmitted (D6).
    /// 422 when the file cannot be built (data incomplete or codes to complete, stay of more than 30 days, a name that
    /// cannot be written with the letters the portal accepts).
    /// </summary>
    [HttpGet("{bookingId:guid}/record-file")]
    [Authorize(Policy = CasazenPolicies.GuestRead)]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> DownloadRecordFile(Guid bookingId)
    {
        var (_, denied) = await AuthorizeBookingAsync(bookingId, BookingOperations.Read);
        if (denied is not null)
            return denied;

        var file = await alloggiatiWebService.BuildRecordFileAsync(bookingId);

        logger.LogInformation(
            "User {UserId} downloaded the Alloggiati record file of booking {BookingId}: {LineCount} lines",
            User.GetUserId(), bookingId, file.LineCount);
        Response.Headers.CacheControl = "private, no-store";
        return File(file.Content, "text/plain; charset=utf-8", file.FileName);
    }

    [HttpGet("{bookingId:guid}/guest-progress")]
    public async Task<ActionResult<AlloggiatiGuestProgressDto>> GetGuestProgress(Guid bookingId)
    {
        var (_, denied) = await AuthorizeBookingAsync(bookingId, BookingOperations.Read);
        if (denied is not null)
            return denied;

        var summary = await alloggiatiWebService.GetGuestSummaryAsync(bookingId);
        return Ok(AlloggiatiGuestProgressDto.From(summary));
    }

    /// <summary>
    /// Full document numbers of the guests of the stay (the summary shows them masked, CO-09). Host of the booking with
    /// <c>guest.read</c> only; every request is logged with the user and the positions (audit), never the numbers.
    /// <paramref name="position"/> limits the answer to one guest.
    /// </summary>
    /// <remarks>
    /// <para><b>Whose number.</b> The single guests and the heads of the stay (<see cref="AlloggiatiRecordRules.RequiresDocument"/>) and, in a stay of a property in canton Ticino
    /// (NF-132), every <b>adult</b> family or group member the police file notifies on their own row, whose document the Ticino check-in stores: the host's edit dialog fills each guest by
    /// <c>position</c> from this answer, so the number of the second adult is no longer typed again (<see cref="IStayGuestService.GetDocumentNumberPositionsAsync"/>, the predicate the check-in
    /// and the save of the guests use). Any other stay answers exactly what it always did: an Italian stay, and a stay of another canton, only its single guests and heads.</para>
    /// <para><b>Never</b> the number of a minor family or group member, of a guest with no number stored, or of a member of a group of six or more (only its leader is a row). The same policy,
    /// the same check of the booking and of its org (<c>AuthorizeBookingAsync</c>: a booking of another org is a 404, one the caller may not read a 403) and the same audit line as before: the
    /// user, the booking and the <b>positions</b>, never a number.</para>
    /// <para>The summary of the guests (<see cref="AlloggiatiGuestSummaryDto"/>) is unchanged: it asks this answer when one of its rows <c>requiresDocument</c> and has a masked number
    /// (the head of a stay, whose number the Ticino check-in always stores); the row of a member keeps <c>requiresDocument</c> false and no masked number, and the dialog reads its kind, its place
    /// of issue and its masked number from the guest of the check-in wizard of the same position.</para>
    /// </remarks>
    [HttpGet("{bookingId:guid}/stay-guests/document-numbers")]
    [Authorize(Policy = CasazenPolicies.GuestRead)]
    public async Task<ActionResult<IEnumerable<StayGuestDocumentNumberDto>>> GetDocumentNumbers(
        Guid bookingId,
        [FromQuery] int? position)
    {
        var (booking, denied) = await AuthorizeBookingAsync(bookingId, BookingOperations.Read);
        if (denied is not null)
            return denied;

        var guests = await stayGuestService.GetForBookingAsync(booking!, HttpContext.RequestAborted);
        var withNumber = await stayGuestService.GetDocumentNumberPositionsAsync(booking!, guests, HttpContext.RequestAborted);
        var numbers = guests
            .Where(g => position is null || g.Position == position)
            .Where(g => withNumber.Contains(g.Position) && !string.IsNullOrWhiteSpace(g.DocumentNumber))
            .Select(g => new StayGuestDocumentNumberDto
            {
                Position = g.Position,
                StayGuestId = g.Id == Guid.Empty ? null : g.Id,
                DocumentNumber = g.DocumentNumber,
            })
            .ToList();

        logger.LogInformation(
            "User {UserId} viewed the document numbers of booking {BookingId}, positions {Positions}",
            User.GetUserId(), bookingId, string.Join(',', numbers.Select(n => n.Position)));
        return Ok(numbers);
    }

    [HttpPut("{bookingId:guid}/stay-guests")]
    [Authorize(Policy = CasazenPolicies.AlloggiatiSubmit)]
    public async Task<ActionResult<AlloggiatiGuestSummaryDto>> ReplaceStayGuests(
        Guid bookingId,
        [FromBody] ReplaceStayGuestsRequest request)
    {
        var (booking, denied) = await AuthorizeBookingAsync(bookingId, AlloggiatiOperations.Submit);
        if (denied is not null)
            return denied;

        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        var userId = User.GetUserId();
        if (string.IsNullOrEmpty(userId))
            return Unauthorized();

        var result = await stayGuestService.ReplaceAsync(
            booking!,
            request.Guests.Select(g => g.ToInput()).ToList(),
            StayGuestAuthor.Host(userId),
            vehiclePlate: request.VehiclePlate,
            cancellationToken: HttpContext.RequestAborted);
        if (!result.Success)
        {
            foreach (var error in result.Errors)
                ModelState.AddModelError(error.ModelStateKey(nameof(request.Guests)), localizer[error.MessageKey, error.MessageArgs]);
            return ValidationProblem(ModelState);
        }

        logger.LogInformation(
            "Guests of booking {BookingId} replaced by the host {UserId}: {GuestCount} guests",
            bookingId, userId, result.Guests.Count);
        var summary = await alloggiatiWebService.GetGuestSummaryAsync(bookingId);

        // Same as the guest portal: complete data schedules the communication for the arrival day (idempotent). The data
        // is saved: a scheduling failure is logged, and from the arrival day the booking shows "to send manually" anyway.
        if (summary.DataComplete)
        {
            try
            {
                await alloggiatiReportScheduler.EnsureScheduledAsync(bookingId);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Alloggiati report of booking {BookingId} could not be scheduled after the host entry", bookingId);
            }
        }

        return Ok(AlloggiatiGuestSummaryDto.From(summary));
    }

    [HttpGet("codes")]
    public async Task<ActionResult<IEnumerable<AlloggiatiCodeEntryDto>>> SearchCodes([FromQuery] string? list, [FromQuery] string? q)
    {
        if (!AlloggiatiCodeLists.TryParse(list, out var tables))
            return this.ApiProblem(StatusCodes.Status400BadRequest, CodeListUnknownCode, "AlloggiatiCodeListUnknown");

        var results = await codeTableService.SearchAsync(tables, q ?? string.Empty, CodeSearchLimit, HttpContext.RequestAborted);
        return Ok(results.Select(AlloggiatiCodeEntryDto.From));
    }

    /// <summary>
    /// Records that the host sent the schedina on the Questura portal on <c>sentOn</c>. The status becomes
    /// <c>InviatoManualmente</c> (declared by the host), never <c>Inviato</c>, which needs a real receipt.
    /// </summary>
    [HttpPost("{bookingId:guid}/mark-sent-manually")]
    [Authorize(Policy = CasazenPolicies.AlloggiatiSubmit)]
    public async Task<ActionResult<AlloggiatiStatusDto>> MarkSentManually(
        Guid bookingId,
        [FromBody] MarkAlloggiatiSentManuallyRequest request)
    {
        var (_, denied) = await AuthorizeBookingAsync(bookingId, AlloggiatiOperations.Submit);
        if (denied is not null)
            return denied;

        var status = await alloggiatiWebService.MarkSentManuallyAsync(bookingId, request.SentOn!.Value, User.GetUserId());
        logger.LogInformation("Alloggiati communication of booking {BookingId} declared sent manually", bookingId);
        return Ok(AlloggiatiStatusDto.From(status));
    }

    /// <summary>
    /// Sends the communication now for a property on the direct route, with every check of the scheduled submission, and answers 200 only when the
    /// portal acknowledged every record. Everywhere else 422 and nothing is changed: the host sends the schedina on the portal (typing it or
    /// uploading the <c>record-file</c>) and uses <c>mark-sent-manually</c>.
    /// </summary>
    [HttpPost("{bookingId:guid}/send")]
    [Authorize(Policy = CasazenPolicies.AlloggiatiSubmit)]
    public async Task<IActionResult> SendManual(Guid bookingId)
    {
        var (booking, denied) = await AuthorizeBookingAsync(bookingId, AlloggiatiOperations.Submit);
        if (denied is not null)
            return denied;

        var outcome = directSender is null
            ? DirectAlloggiatiSendOutcome.NotAvailable
            // A page closed halfway must not cut a submission the portal may already have accepted.
            : await directSender.SendAsync(booking!.OrgId, bookingId, CancellationToken.None);
        logger.LogInformation("Alloggiati communication of booking {BookingId} asked by {UserId}: {Outcome}", bookingId, User.GetUserId(), outcome);

        return outcome switch
        {
            DirectAlloggiatiSendOutcome.Accepted => Ok(AlloggiatiStatusDto.From(await alloggiatiWebService.GetStatusAsync(bookingId))),
            DirectAlloggiatiSendOutcome.NotAccepted => this.ApiProblem(StatusCodes.Status409Conflict, "alloggiati_send_not_accepted", "AlloggiatiSendNotAccepted"),
            DirectAlloggiatiSendOutcome.ToVerify => this.ApiProblem(StatusCodes.Status409Conflict, "alloggiati_send_to_verify", "AlloggiatiSendToVerify"),
            DirectAlloggiatiSendOutcome.NotReady => this.ApiProblem(StatusCodes.Status409Conflict, "alloggiati_send_not_ready", "AlloggiatiSendNotReady"),
            DirectAlloggiatiSendOutcome.Unreachable => this.ApiProblem(StatusCodes.Status503ServiceUnavailable, "alloggiati_unreachable", "AlloggiatiPortalUnreachable"),
            _ => this.ApiProblem(StatusCodes.Status422UnprocessableEntity, TransmissionUnavailableCode, "AlloggiatiTransmissionUnavailable"),
        };
    }

    /// <summary>
    /// TN-3: the booking must be visible (tenant filter, otherwise 404) and the caller must hold
    /// <paramref name="operation"/> on its property (org, permission, ownership; otherwise 403).
    /// </summary>
    private async Task<(Booking? Booking, ActionResult? Denied)> AuthorizeBookingAsync(
        Guid bookingId,
        HostOperationRequirement operation)
    {
        var booking = await bookingService.GetBookingAsync(bookingId);
        if (booking is null)
            return (null, NotFound());

        var property = await hostResources.ForPropertyAsync(booking.PropertyId, HttpContext.RequestAborted);
        if (property is null)
            return (null, NotFound());

        if (!await authorizationService.IsAuthorizedAsync(User, property with { OrgId = booking.OrgId }, operation))
        {
            logger.LogWarning(
                "User {UserId} denied {Permission} on the Alloggiati data of booking {BookingId}",
                User.GetUserId(), operation.PermissionKey, bookingId);
            return (null, Forbid());
        }

        return (booking, null);
    }

    private async Task<ComplianceStayStatus?> GetStayStatusAsync(Guid bookingId)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null
            || await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, HttpContext.RequestAborted) is not { } scope)
        {
            return null;
        }

        return await complianceStatus.GetStayStatusAsync(scope, bookingId, HttpContext.RequestAborted);
    }

    private async Task<bool> CanAccessPropertyAsync(Guid propertyId)
    {
        var userId = User.GetUserId();
        if (userId is null)
            return false;

        return await propertyAuthorizationService.CanAccessPropertyAsync(userId, propertyId, GetUserRoles());
    }

    private IEnumerable<string> GetUserRoles() =>
        User.FindAll(ClaimTypes.Role).Select(c => c.Value);

    private static AlloggiatiSummaryDto MapSummary(AlloggiatiSummaryInfo info, bool readyToSend) =>
        new()
        {
            BookingId = info.BookingId,
            GuestName = info.GuestName,
            PropertyName = info.PropertyName,
            CheckInDate = info.CheckInDate,
            Status = info.Status,
            DataComplete = info.DataComplete,
            IsOverdue = info.IsOverdue,
            HoursUntilDeadline = info.HoursUntilDeadline,
            DeadlineAt = info.DeadlineAt,
            IsShortStay = info.IsShortStay,
            PropertyId = info.PropertyId,
            BookingCode = info.BookingCode,
            GuestCount = info.GuestCount,
            ReadyToSend = readyToSend,
        };
}
