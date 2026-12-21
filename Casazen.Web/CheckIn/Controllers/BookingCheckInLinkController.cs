using Casazen.Core.Utilities;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Services;
using Casazen.Core.Features;
using Casazen.Core.Operations.Contracts;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.CheckIn;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// The guest check-in link of a booking, host side (US-020, CO-09, A5-26): state of the current link and of its email, a
/// new link to copy, a new link sent by email. The link is always returned to the host, whatever happens to the email,
/// so a wrong address or a provider error never leaves the host without a way to reach the guest. Only the hash of a
/// token is stored: a link can be copied when it is issued, and a new one replaces the previous one.
/// </summary>
/// <remarks>
/// TN-3: a booking of another org is invisible (404); on a visible one the caller needs <c>booking.read</c> or
/// <c>booking.write</c> on its property (otherwise 403). Moved from <c>BookingsController</c>, same routes.
/// </remarks>
[ApiController]
[Route("api/bookings")]
[Authorize(Policy = CasazenPolicies.BookingRead)]
public class BookingCheckInLinkController(
    IBookingService bookingService,
    IHostResourceLookup hostResources,
    IAuthorizationService authorizationService,
    IGuestCheckInService checkInService,
    IGuestCheckInLinkEmailQueue linkEmails,
    PublicSiteLinks publicSiteLinks,
    ILogger<BookingCheckInLinkController> logger,
    TimeProvider? timeProvider = null,
    ICheckInLinkDeliveryService? deliveries = null,
    AgencyDomainLinks? agencyLinks = null,
    ManualCheckInRelease? releases = null,
    IFeatureFlags? flags = null,
    IStayJourneyService? journeys = null) : ControllerBase
{
    public const string BookingNotEligibleCode = "checkin_link_booking_not_eligible";

    /// <summary>409: the guest has already completed the check-in (the host corrects the data in the Alloggiati tab).</summary>
    public const string AlreadyCompletedCode = "checkin_already_completed";

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    [HttpGet("{id:guid}/checkin-session")]
    [ProducesResponseType(typeof(CheckInSessionStatusResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CheckInSessionStatusResponse>> GetCheckInSession(Guid id)
    {
        var (booking, denied) = await AuthorizeBookingAsync(id, BookingOperations.Read);
        if (denied is not null)
            return denied;

        var session = await checkInService.GetSessionForBookingAsync(id);
        var now = _clock.GetUtcNow().UtcDateTime;
        var result = CheckInSessionStatusResponse.From(session, IsEligible(booking!.Status), now);
        if (releases is not null && flags?.IsEnabled(FeatureFlags.CheckInFollowUp) == true)
        {
            var ct = HttpContext.RequestAborted;
            result.ManualReleaseAt = await releases.ReleasedAtAsync(booking.OrgId, id, ct);
            var today = RomeCalendar.DateInRome(now);
            var followUpStarts = DateOnly.FromDateTime(booking.CheckInDate).AddDays(-2);
            if (IsEligible(booking.Status) && booking.NoShowAt is null &&
                today >= followUpStarts && today < DateOnly.FromDateTime(booking.CheckOutDate))
            {
                if (session is not null && flags.IsEnabled(FeatureFlags.CheckInIdentityVerification))
                    result.IdentityAction = await releases.IdentityActionAsync(booking.OrgId, id, ct);
                if (flags.IsEnabled(FeatureFlags.ScheduledArrivalAccess))
                    result.ArrivalCodeAvailable = await releases.IsArrivalCodeAvailableAsync(booking.OrgId, id, ct);
                result.ShowCheckInFollowUp = session?.IsCompleted != true || result.ManualReleaseAt is not null
                    || result.IdentityAction is not null;
            }
        }
        return Ok(result);
    }

    /// <summary>
    /// Where the check-in link of the booking stands on its way to the guest (E23/F01/US01/T01, T02, NF-122): the channel (<c>Email</c>, <c>PortalChat</c>, <c>Manual</c>), the state
    /// (<c>Sent</c>, a waiting state or <c>Failed</c>) with its stable error code, and the link to copy («Copia link»), which is returned <b>only</b> to a caller who can already
    /// copy one (<c>booking.write</c> on the property, as for <c>POST .../checkin/link</c>) and only while the delivery waits or failed and the link can still be opened. A booking
    /// with no delivery record answers 200 with an empty body of members. A booking of another org is a 404, whatever the permission. The answer can hold the link, a secret that opens the
    /// guest page, so it is private: <c>Cache-Control: no-store</c> (<see cref="PrivateAnswerAttribute"/>).
    /// </summary>
    [HttpGet("{id:guid}/checkin/link-delivery")]
    [PrivateAnswer]
    [ProducesResponseType(typeof(CheckInLinkDeliveryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CheckInLinkDeliveryResponse>> GetCheckInLinkDelivery(Guid id)
    {
        var (booking, denied) = await AuthorizeBookingAsync(id, BookingOperations.Read);
        if (denied is not null)
            return denied;

        var service = deliveries ?? throw new InvalidOperationException("The delivery of the check-in link is not registered (AddCheckInLinkDelivery).");

        var canCopy = IsEligible(booking!.Status) && await CanAsync(booking, BookingOperations.Write);
        var view = await service.GetAsync(booking.OrgId, booking.Id, includeLink: canCopy, HttpContext.RequestAborted);
        return Ok(CheckInLinkDeliveryResponse.From(view));
    }

    [HttpPost("{id:guid}/checkin/link")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(CheckInLinkResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<CheckInLinkResponse>> CreateCheckInLink(Guid id) => IssueAsync(id, sendEmail: false);

    [HttpPost("{id:guid}/checkin/resend-link")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [ProducesResponseType(typeof(CheckInLinkResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<CheckInLinkResponse>> ResendCheckInLink(Guid id) => IssueAsync(id, sendEmail: true);

    [HttpPost("{id:guid}/checkin/remind")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [FeatureGate(FeatureFlags.StayJourney)]
    [ProducesResponseType(typeof(CheckInReminderResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<CheckInReminderResult>> RemindCheckIn(Guid id)
    {
        var (booking, denied) = await AuthorizeBookingAsync(id, BookingOperations.Write);
        if (denied is not null)
            return denied;

        var now = _clock.GetUtcNow().UtcDateTime;
        if (booking!.CheckInManualReminderAt is { } last && now - last < TimeSpan.FromHours(CheckInReminderErrors.MinimumHoursBetween))
            return this.ApiProblem(StatusCodes.Status429TooManyRequests, CheckInReminderErrors.TooSoon, CheckInReminderErrors.TooSoonMessageKey,
                CheckInReminderErrors.MinimumHoursBetween);

        var issued = await IssueAsync(id, sendEmail: true);
        if (issued.Result is not OkObjectResult)
            return issued.Result!;

        var service = journeys ?? throw new InvalidOperationException("The stay journey is not registered (AddCasazenBookingOperations).");
        await service.RecordReminderAsync(booking.OrgId, booking.Id, now, HttpContext.RequestAborted);
        var entry = await service.GetAsync(booking.OrgId, booking.Id, HttpContext.RequestAborted);
        return Ok(new CheckInReminderResult(now, entry?.Booking.NextReminderAt));
    }

    private async Task<ActionResult<CheckInLinkResponse>> IssueAsync(Guid id, bool sendEmail)
    {
        var (booking, denied) = await AuthorizeBookingAsync(id, BookingOperations.Write);
        if (denied is not null)
            return denied;

        if (!IsEligible(booking!.Status))
            return this.ApiProblem(StatusCodes.Status409Conflict, BookingNotEligibleCode, "CheckInLinkBookingNotEligible");

        var current = await checkInService.GetSessionForBookingAsync(id);
        if (current?.IsCompleted == true)
            return this.ApiProblem(StatusCodes.Status409Conflict, AlreadyCompletedCode, "CheckInAlreadyCompleted");

        publicSiteLinks.EnsureConfigured();

        var agency = await agencyLinks.ForOrgOrPlatformAsync(publicSiteLinks, booking.OrgId, HttpContext.RequestAborted);
        var link = await checkInService.IssueLinkAsync(booking.Id, booking.OrgId);

        await EndDeliveryAsync(booking);

        var email = sendEmail
            ? await linkEmails.QueueAsync(link.SessionId, link.Token, HttpContext.RequestAborted)
            : new GuestCheckInLinkEmailOutcome(GuestCheckInLinkEmailStatus.NotRequested);

        logger.LogInformation(
            "Check-in link of booking {BookingId} issued by user {UserId}, email {EmailStatus}",
            id, User.GetUserId(), email.Status);

        return Ok(new CheckInLinkResponse
        {
            CheckInLink = agency.GuestCheckIn(link.Token),
            ExpiresAt = link.ExpiresAt,
            EmailStatus = email.Status,
            EmailError = email.Error,
        });
    }

    /// <summary>
    /// TN-3: the booking must be visible (tenant filter, otherwise 404) and the caller must hold
    /// <paramref name="operation"/> on its property (otherwise 403).
    /// </summary>
    private async Task<(Booking? Booking, ActionResult? Denied)> AuthorizeBookingAsync(
        Guid bookingId,
        HostOperationRequirement operation)
    {
        var booking = await bookingService.GetBookingAsync(bookingId);
        if (booking is null)
            return (null, BookingNotFound());

        var property = await hostResources.ForPropertyAsync(booking.PropertyId, HttpContext.RequestAborted);
        if (property is null)
            return (null, BookingNotFound());

        if (!await authorizationService.IsAuthorizedAsync(User, property with { OrgId = booking.OrgId }, operation))
        {
            logger.LogWarning(
                "User {UserId} denied {Permission} on the check-in link of booking {BookingId}",
                User.GetUserId(), operation.PermissionKey, bookingId);
            return (null, Forbid());
        }

        return (booking, null);
    }

    private async Task<bool> CanAsync(Booking booking, HostOperationRequirement operation)
    {
        var property = await hostResources.ForPropertyAsync(booking.PropertyId, HttpContext.RequestAborted);
        return property is not null
               && await authorizationService.IsAuthorizedAsync(User, property with { OrgId = booking.OrgId }, operation);
    }

    private async Task EndDeliveryAsync(Booking booking)
    {
        if (deliveries is null)
            return;

        try
        {
            await deliveries.EndAsync(booking.OrgId, booking.Id, CheckInLinkEndReasons.HostLink, HttpContext.RequestAborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The delivery of the check-in link of booking {BookingId} could not be ended after the host issued a link", booking.Id);
        }
    }

    private static bool IsEligible(BookingStatus status) =>
        status is BookingStatus.Confirmed or BookingStatus.CheckedIn;

    private ObjectResult BookingNotFound() =>
        this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "BookingNotFound");
}
