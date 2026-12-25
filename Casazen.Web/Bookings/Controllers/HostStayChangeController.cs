using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Exceptions;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/bookings/{bookingId:guid}/guest-stay-change")]
[FeatureGate(FeatureFlags.GuestPortal)]
[Authorize(Policy = CasazenPolicies.BookingWrite)]
[PrivateAnswer]
public sealed class HostStayChangeController(AppDbContext db, IHostResourceLookup resources,
    IAuthorizationService authorization, IHostBookingService bookings, IGuestStayOffers offers, TimeProvider clock) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Read(Guid bookingId, CancellationToken ct)
    {
        var (booking, _, denied) = await Access(bookingId, ct);
        if (denied is not null)
            return denied;

        var change = await Changes(booking!).Where(change => change.ApprovedAt == null && change.RejectedAt == null).SingleOrDefaultAsync(ct);
        var offer = await offers.LatestAsync(booking!.OrgId, bookingId, ct);
        return Ok(new
        {
            pending = change is null ? null : GuestStayChangeController.StayChangeView.From(change),
            offer = GuestStayChangeController.StayOfferView.FromOpen(offer),
            lastOffer = GuestStayChangeController.LastOfferView.From(offer, clock.GetUtcNow().UtcDateTime)
        });
    }

    [HttpPost("{id:guid}/approve")]
    public async Task<IActionResult> Approve(Guid bookingId, Guid id, CancellationToken ct)
    {
        var (booking, resource, denied) = await Access(bookingId, ct);
        if (denied is not null)
            return denied;

        var change = await Changes(booking!).SingleOrDefaultAsync(change => change.Id == id, ct);
        if (change is null)
            return NotFound();
        if (change.ApprovedAt is not null)
            return NoContent();

        var canMoveMoney = await authorization.IsAuthorizedAsync(User, resource!, PaymentOperations.Write);
        await bookings.UpdateAsync(HostBookingUpdate.ForGuestChange(change, User.GetUserId(), canMoveMoney), CancellationToken.None);
        return NoContent();
    }

    [HttpPost("{id:guid}/decline")]
    public async Task<IActionResult> Decline(Guid bookingId, Guid id, CancellationToken ct)
    {
        var (booking, _, denied) = await Access(bookingId, ct);
        if (denied is not null)
            return denied;

        var changes = Changes(booking!).Where(change => change.Id == id);
        var now = clock.GetUtcNow().UtcDateTime;
        var changed = await changes.Where(change => change.ApprovedAt == null && change.RejectedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(change => change.RejectedAt, now), ct);
        if (changed == 1 || await changes.AnyAsync(change => change.RejectedAt != null, ct))
            return NoContent();
        if (await changes.AnyAsync(ct))
            throw new DomainConflictException("guest_stay_change_stale", "GuestStayChangeStale");

        return NotFound();
    }

    [HttpPost("offer/{offerId:guid}/withdraw")]
    public async Task<IActionResult> WithdrawOffer(Guid bookingId, Guid offerId, CancellationToken ct)
    {
        var (booking, _, denied) = await Access(bookingId, ct);
        if (denied is not null)
            return denied;

        await offers.WithdrawAsync(booking!.OrgId, bookingId, offerId, ct);
        return NoContent();
    }

    private async Task<(Booking?, HostResource?, IActionResult?)> Access(Guid bookingId, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking().SingleOrDefaultAsync(b => b.Id == bookingId, ct);
        if (booking is null || await resources.ForPropertyAsync(booking.PropertyId, ct) is not { } property)
            return (null, null, NotFound());

        var scope = property with { OrgId = booking.OrgId };
        if (!await authorization.IsAuthorizedAsync(User, scope, BookingOperations.Write))
            return (null, null, Forbid());
        return (booking, scope, null);
    }

    private IQueryable<GuestStayChange> Changes(Booking booking) => db.GuestStayChanges.AsNoTracking()
        .Where(change => change.BookingId == booking.Id && change.OrgId == booking.OrgId);
}
