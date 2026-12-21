using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Guests.Contracts;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// Guests of the caller's org (TN-1). Every action is scoped to the caller's org: a guest of another
/// org answers 404, exactly like a missing one. Since SR-04b it is also scoped to the properties the caller reaches (AM-03): a
/// caller limited to some properties reaches only the guests that have a stay at one of them, with their document number and
/// scan, and any other guest answers 404 too; a guest with no stay at all is reached only by who reaches the whole org.
/// Responses are DTOs, never the entity.
/// </summary>
// Every action but Search asks guest.read: Search is also open, with GuestListInsights on, to booking.read alone, and then hides the contacts.
[ApiController]
[Route("api/[controller]")]
[Authorize]
public class GuestsController(
    IGuestService guestService,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    IFileStorage fileStorage,
    IAuthorizationService authorizationService,
    ILogger<GuestsController> logger,
    IFeatureFlags? featureFlags = null) : ControllerBase
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    public const int SearchMaxBodyBytes = 4096;

    public const string DocumentScanMissingCode = "guest_document_scan_missing";

    public const string DocumentNumberMissingCode = "guest_document_number_missing";

    private const string GuestDocumentKeyPrefix = "guest-documents/";

    /// <summary>
    /// Kept only for the web app deployed before <see cref="Search"/>: the search is matched against the e-mail and the phone too, and a URL
    /// must not carry them.
    /// </summary>
    [Authorize(Policy = CasazenPolicies.GuestRead)]
    [HttpGet]
    public Task<ActionResult<PagedResultDto<GuestSummaryDto>>> GetAll(
        [FromQuery] string? search,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = DefaultPageSize) =>
        ListAsync(search, page, pageSize);

    /// <summary>
    /// The same list as <see cref="GetAll"/>, with the search in the body: it can be an e-mail address or a phone number, and a URL ends up in
    /// proxy and access logs.
    /// </summary>
    [HttpPost("search")]
    [Authorize(Policy = CasazenPolicies.BookingRead)]
    [RequestSizeLimit(SearchMaxBodyBytes)]
    [ProducesResponseType(typeof(GuestListPageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<GuestListPageDto>> Search([FromBody] GuestSearchRequest request)
    {
        var mayReadGuests = (await authorizationService.AuthorizeAsync(User, CasazenPolicies.GuestRead)).Succeeded;
        var insights = featureFlags?.IsEnabled(FeatureFlags.GuestListInsights) == true;
        if (!mayReadGuests && !insights)
            return Forbid();

        if (!insights)
            return (await ListAsync(request.Search, request.Page, request.PageSize)).Result!;

        // Marketing consent is guest personal data: without guest.read it is neither shown, filtered nor counted.
        if (!mayReadGuests && request.Status == GuestListStatus.MarketingConsent)
            return Forbid();

        // A group is a marketing audience: its rules read consent and spending, so only who may work on the groups filters by one.
        if (request.SegmentId is not null
            && (!mayReadGuests || !(await authorizationService.AuthorizeAsync(User, CasazenPolicies.Marketing)).Succeeded))
        {
            return Forbid();
        }

        var scope = await ResolveScopeAsync();
        if (scope is null)
            return Forbid();

        var query = new GuestListQuery(
            request.Search,
            request.Status ?? GuestListStatus.All,
            request.Country,
            request.Language,
            request.PropertyId,
            request.Sort ?? GuestListSort.Recent,
            Math.Max(request.Page, 1),
            Math.Clamp(request.PageSize, 1, MaxPageSize),
            SearchContacts: mayReadGuests,
            SegmentId: request.SegmentId);
        var result = await guestService.GetGuestListAsync(scope, query, HttpContext.RequestAborted);

        return new GuestListPageDto
        {
            Items = result.Items.Select(row => GuestDtoMapper.ToSummary(row, mayReadGuests)).ToList(),
            TotalCount = result.TotalCount,
            Page = query.Page,
            PageSize = query.PageSize,
            Counts = new GuestListCountsDto(
                result.Counts.All, result.Counts.InHouse, result.Counts.ArrivingSoon, result.Counts.Returning,
                mayReadGuests ? result.Counts.MarketingConsent : null),
            PersonalDataHidden = !mayReadGuests,
        };
    }

    [Authorize(Policy = CasazenPolicies.GuestRead)]
    [HttpGet("{id}")]
    public async Task<ActionResult<GuestDto>> GetById(Guid id)
    {
        logger.LogInformation("Retrieving guest: {GuestId}", id);

        var guest = await FindGuestAsync(id);
        if (guest is null)
            return GuestNotFound();

        return Ok(GuestDtoMapper.ToDto(guest));
    }

    /// <summary>
    /// Full document number of a guest (CO-14): every other answer shows it masked (<c>*****</c> plus the last 3
    /// characters). Explicit action like the stay guests' one (CO-09): guest of the caller's org that the caller reaches (another
    /// org's guest, or one with no stay at a property the caller reaches, answers 404), <c>guest.read</c> on it (TN-3, otherwise
    /// 403), never cached; every request is logged with the user and the guest (audit), never with the number. 404
    /// <c>guest_document_number_missing</c> when there is none.
    /// </summary>
    [Authorize(Policy = CasazenPolicies.GuestRead)]
    [HttpGet("{id:guid}/document-number")]
    [ProducesResponseType(typeof(GuestDocumentNumberDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<GuestDocumentNumberDto>> GetDocumentNumber(Guid id)
    {
        var guest = await FindGuestAsync(id);
        if (guest is null)
            return GuestNotFound();

        if (!await authorizationService.IsAuthorizedAsync(User, HostResource.ForOrg(guest.OrgId), GuestOperations.Read))
        {
            logger.LogWarning("User {UserId} denied the document number of guest {GuestId}", User.GetUserId(), id);
            return Forbid();
        }

        if (string.IsNullOrWhiteSpace(guest.DocumentNumber))
            return this.ApiProblem(StatusCodes.Status404NotFound, DocumentNumberMissingCode, "GuestDocumentNumberMissing");

        logger.LogInformation("User {UserId} viewed the document number of guest {GuestId}", User.GetUserId(), id);
        Response.Headers.CacheControl = "private, no-store";
        return Ok(new GuestDocumentNumberDto { GuestId = guest.Id, DocumentNumber = guest.DocumentNumber.Trim() });
    }

    /// <summary>
    /// Downloads the identity document scan the guest uploaded (FD-07 open point, CO-09). The scan lives in the private
    /// bucket and is read only here: guest of the caller's org that the caller reaches (another org's guest, or one with no stay
    /// at a property the caller reaches, answers 404), <c>guest.read</c> on it (TN-3, otherwise 403), never cached; every download
    /// is logged with the user and the guest (audit).
    /// </summary>
    [Authorize(Policy = CasazenPolicies.GuestRead)]
    [HttpGet("{id:guid}/document-scan")]
    [ProducesResponseType(typeof(FileStreamResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DownloadDocumentScan(Guid id)
    {
        var guest = await FindGuestAsync(id);
        if (guest is null)
            return GuestNotFound();

        if (!await authorizationService.IsAuthorizedAsync(User, HostResource.ForOrg(guest.OrgId), GuestOperations.Read))
        {
            logger.LogWarning("User {UserId} denied the document scan of guest {GuestId}", User.GetUserId(), id);
            return Forbid();
        }

        var key = guest.DocumentScanUrl;
        if (!StorageKeys.IsValid(key) || !key!.StartsWith(GuestDocumentKeyPrefix, StringComparison.Ordinal))
            return this.ApiProblem(StatusCodes.Status404NotFound, DocumentScanMissingCode, "GuestDocumentScanMissing");

        var content = await fileStorage.OpenReadAsync(StorageBucket.Private, key, HttpContext.RequestAborted);
        if (content is null)
        {
            logger.LogWarning("Stored document scan missing for guest {GuestId}", id);
            return this.ApiProblem(StatusCodes.Status404NotFound, DocumentScanMissingCode, "GuestDocumentScanMissing");
        }

        logger.LogInformation("User {UserId} downloaded the document scan of guest {GuestId}", User.GetUserId(), id);
        Response.Headers.CacheControl = "private, no-store";
        var extension = Path.GetExtension(key).ToLowerInvariant();
        return File(content, StorageKeys.ContentTypeFor(key), $"documento-ospite{extension}");
    }

    [Authorize(Policy = CasazenPolicies.GuestRead)]
    [HttpPost]
    [Authorize(Policy = "RequireContext:short-rent:guest.write")]
    public async Task<ActionResult<GuestDto>> Create([FromBody] CreateGuestRequest request)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        logger.LogInformation("Creating guest");

        var orgId = await ResolveOrgIdAsync();
        if (orgId is null)
            return Forbid();

        var guest = new Guest
        {
            FirstName = request.FirstName,
            LastName = request.LastName,
            Email = request.Email,
            PhoneNumber = request.PhoneNumber ?? string.Empty,
            Address = request.Address ?? string.Empty,
            City = request.City ?? string.Empty,
            PostalCode = request.PostalCode ?? string.Empty,
            Country = request.Country ?? string.Empty,
            Notes = request.Notes ?? string.Empty,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var created = await guestService.CreateGuestAsync(orgId.Value, guest, HttpContext.RequestAborted);
        logger.LogInformation("Guest created: {GuestId}", created.Id);
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, GuestDtoMapper.ToDto(created));
    }

    [Authorize(Policy = CasazenPolicies.GuestRead)]
    [HttpPut("{id}")]
    [Authorize(Policy = "RequireContext:short-rent:guest.write")]
    public async Task<ActionResult<GuestDto>> Update(Guid id, [FromBody] UpdateGuestRequest request)
    {
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        logger.LogInformation("Updating guest: {GuestId}", id);

        var existing = await FindGuestAsync(id);
        if (existing is null)
        {
            logger.LogWarning("Guest not found: {GuestId}", id);
            return GuestNotFound();
        }

        existing.FirstName = request.FirstName;
        existing.LastName = request.LastName;
        existing.Email = request.Email;
        existing.PhoneNumber = request.PhoneNumber ?? string.Empty;
        existing.Address = request.Address ?? string.Empty;
        existing.City = request.City ?? string.Empty;
        existing.PostalCode = request.PostalCode ?? string.Empty;
        existing.Country = request.Country ?? string.Empty;
        existing.Notes = request.Notes ?? string.Empty;

        var updated = await guestService.UpdateGuestAsync(existing);
        logger.LogInformation("Guest updated: {GuestId}", updated.Id);
        return Ok(GuestDtoMapper.ToDto(updated));
    }

    /// <summary>
    /// Deletes a guest of the caller's org. Without bookings the row is removed; with past bookings it is
    /// kept (Restrict FK) but marked deleted and anonymized; with an open booking the answer is
    /// 409 <c>guest_has_open_bookings</c>. Never a 500 for the foreign key (A9-11). It needs <c>guest.manage</c> (AM-03), not
    /// <c>guest.write</c>: a collaborator registers and corrects guests but does not delete them. A guest outside the caller's
    /// reach (SR-04b) answers 404.
    /// </summary>
    [Authorize(Policy = CasazenPolicies.GuestRead)]
    [HttpDelete("{id}")]
    [Authorize(Policy = CasazenPolicies.GuestManage)]
    public async Task<IActionResult> Delete(Guid id)
    {
        logger.LogInformation("Deleting guest: {GuestId}", id);

        var scope = await ResolveScopeAsync();
        if (scope is null)
            return GuestNotFound();

        var result = await guestService.DeleteGuestAsync(scope, id, User.GetUserId(), HttpContext.RequestAborted);
        logger.LogInformation("Guest {GuestId} deletion completed: {Result}", id, result);
        return NoContent();
    }

    private async Task<ActionResult<PagedResultDto<GuestSummaryDto>>> ListAsync(string? search, int page, int pageSize)
    {
        logger.LogInformation("Retrieving guests with search term: {HasSearch}", !string.IsNullOrWhiteSpace(search));

        var scope = await ResolveScopeAsync();
        if (scope is null)
            return Forbid();

        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

        var (guests, total) = await guestService.GetGuestsPageAsync(
            scope, search, page, pageSize, HttpContext.RequestAborted);

        return Ok(new PagedResultDto<GuestSummaryDto>
        {
            Items = guests.Select(GuestDtoMapper.ToSummary).ToList(),
            TotalCount = total,
            Page = page,
            PageSize = pageSize,
        });
    }

    private Task<Guid?> ResolveOrgIdAsync() =>
        orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);

    private async Task<HostScope?> ResolveScopeAsync()
    {
        var orgId = await ResolveOrgIdAsync();
        return orgId is null
            ? null
            : await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, HttpContext.RequestAborted);
    }

    private async Task<Guest?> FindGuestAsync(Guid guestId)
    {
        var scope = await ResolveScopeAsync();
        if (scope is null)
            return null;

        return await guestService.GetGuestAsync(scope, guestId, HttpContext.RequestAborted);
    }

    private ObjectResult GuestNotFound() =>
        this.ApiProblem(StatusCodes.Status404NotFound, "guest_not_found", "GuestNotFound");
}
