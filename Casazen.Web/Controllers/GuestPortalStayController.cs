using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

public sealed class GuestPortalStayController(AppDbContext db, PortalCheckInSessions sessions, TimeProvider clock,
    IAccessCodeService accessCodes, IFeatureFlags flags, GuestHouseGuideStorage guides)
    : GuestPortalControllerBase
{
    [HttpGet("stay")]
    public async Task<ActionResult<StayDetails>> GetStay(CancellationToken ct, [FromQuery] string? guideLanguage = null)
    {
        var portal = Portal;
        var tomorrow = clock.TodayInRome().AddDays(1);
        var canEdit = portal.Status == BookingStatus.Confirmed && portal.CheckOutDate >= tomorrow;
        var available = portal.CheckOutDate >= tomorrow && (portal.Status is BookingStatus.Confirmed or BookingStatus.CheckedIn)
            && await sessions.Usable(sessions.ForStay(portal.OrgId, portal.BookingId)).AnyAsync(ct);

        var row = await Booking().AsNoTracking().Select(b => new
        {
            Address = portal.CanSeeReserved ? b.Property.Address : null,
            b.ExpectedArrivalTime,
            b.NoShowAt,
            b.Property.GuestPortalSetupJson,
            HasReview = db.Reviews.Any(r => r.BookingId == b.Id && r.OrgId == b.OrgId),
            b.Property.GuestHouseGuideJson,
            b.Property.HouseRules
        }).SingleOrDefaultAsync(ct);
        if (row is null)
            return LinkInvalid();

        var (guide, accessCodeAvailable) = await VisibleGuideAsync(row.GuestHouseGuideJson, ct);
        guide = guide.ForLanguage(guideLanguage);

        var reviewAvailable = !row.HasReview && GuestPortalSetup.Read(row.GuestPortalSetupJson).ReviewsEnabled is not false
            && ReviewRules.Evaluate(portal.Source, portal.Status, portal.CheckOutDate, clock.TodayInRomeAsDateOnly(), guestPortal: true)
                == ReviewEligibility.Eligible;
        var chatOpen = GuestMessageRules.StateOf(portal.Source, portal.Status, portal.CheckOutDate,
            clock.GetUtcNow().UtcDateTime, guestPortal: true) == GuestThreadState.Open;

        return new StayDetails(row.Address, row.HouseRules, row.ExpectedArrivalTime,
            canEdit && row.NoShowAt is null, available && row.NoShowAt is null, guide, portal.IsOta ? portal.Source.ToString() : null, reviewAvailable, chatOpen, accessCodeAvailable);
    }

    [HttpGet("guide/media/{id:guid}")]
    [FeatureGate(FeatureFlags.GuestGuideMedia)]
    public async Task<IActionResult> GuideMedia(Guid id, [FromServices] GuestGuideFiles files, CancellationToken ct)
    {
        var json = await Booking().Select(b => b.Property.GuestHouseGuideJson).SingleOrDefaultAsync(ct);
        if (json is null)
            return NotFound();
        var (guide, _) = await VisibleGuideAsync(json, ct);
        return await files.ReadAsync(Portal.PropertyId, guide, id, ct);
    }

    private async Task<(GuestHouseGuide, bool)> VisibleGuideAsync(string? json, CancellationToken ct)
    {
        var portal = Portal;
        var guide = guides.Read(portal.PropertyId, json).ForVisitor(portal.CanSeeReserved);
        if (!flags.IsEnabled(FeatureFlags.GuestGuideMedia))
            guide = guide with { Content = null };
        var identityVerification = flags.IsEnabled(FeatureFlags.CheckInIdentityVerification);
        var accessCodeAvailable = (portal.CanSeeReserved && identityVerification
            && await accessCodes.GetReleasableCodeAsync(portal.BookingId, AccessCodeReleaseChannels.Screen, ct) is not null)
            || await accessCodes.GetArrivalCodeAsync(portal.OrgId, portal.BookingId, ct) is not null;
        if (portal.CanSeeReserved && (!string.IsNullOrWhiteSpace(guide.Access) || guide.Content?.Media.Any(m => m.Section == "access") == true
            || guide.Content?.Layout?.ContainsKey("access") == true))
        {
            var accessAllowed = identityVerification ? accessCodeAvailable : await accessCodes.GetHoldReasonAsync(portal.BookingId, ct) is null;
            if (!accessAllowed)
                guide = guide with { Access = null, Content = guide.Content?.WithoutSections("access") };
        }
        return (guide, accessCodeAvailable);
    }

    [HttpPost("access-code")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    public async Task<IActionResult> AccessCode(CancellationToken ct)
    {
        var portal = Portal;
        if (portal.CanSeeReserved && flags.IsEnabled(FeatureFlags.CheckInIdentityVerification))
        {
            var verifiedCode = await accessCodes.ReleaseToGuestAsync(portal.BookingId, AccessCodeReleaseChannels.Screen, ct);
            if (verifiedCode is not null)
                return Ok(new { code = verifiedCode });
        }

        var code = await accessCodes.GetArrivalCodeAsync(portal.OrgId, portal.BookingId, ct);
        if (code is null)
            return LinkInvalid();

        await accessCodes.RecordReleaseAsync(portal.BookingId, AccessCodeReleaseChannels.ArrivalPortal, ct);
        return Ok(new { code });
    }

    [HttpPut("arrival")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    public async Task<IActionResult> SetArrival(ArrivalRequest request, CancellationToken ct)
    {
        if (!ArrivalTimeRules.TryNormalize(request.Time, out var arrival))
            return BadRequest();

        var now = clock.GetUtcNow().UtcDateTime;
        var tomorrow = clock.TodayInRome().AddDays(1);
        var changed = await Booking().Where(b =>
                b.CheckOutDate >= tomorrow && b.Status == BookingStatus.Confirmed && b.NoShowAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.ExpectedArrivalTime, arrival).SetProperty(b => b.UpdatedAt, now), ct);
        return changed == 1 ? NoContent() : LinkInvalid();
    }

    private IQueryable<Booking> Booking()
    {
        var portal = Portal;
        return db.Bookings.Where(b => b.Id == portal.BookingId && b.OrgId == portal.OrgId && b.PropertyId == portal.PropertyId);
    }

    public sealed record StayDetails(string? Address, string HouseRules, string? ArrivalTime, bool CanEditArrival, bool CheckInAvailable, GuestHouseGuide Guide,
        string? BookingChannel, bool ReviewAvailable, bool ChatOpen, bool AccessCodeAvailable = false);

    public sealed record ArrivalRequest(string? Time);
}
