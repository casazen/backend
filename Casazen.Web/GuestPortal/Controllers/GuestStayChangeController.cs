using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

public sealed class GuestStayChangeController(AppDbContext db, IGuestStayChangeService changes, IGuestStayOffers offers, TimeProvider clock) : GuestPortalControllerBase
{
    [HttpGet("stay-change")]
    public async Task<IActionResult> Read(CancellationToken ct)
    {
        if (await FindBooking(ct) is not { } booking)
            return LinkInvalid();

        var latest = await changes.LatestAsync(booking.OrgId, booking.Id, ct);
        var waits = latest is { ApprovedAt: null, RejectedAt: null };
        var offer = await offers.LatestAsync(booking.OrgId, booking.Id, ct);
        var (adults, children) = BookingGuestCounts.Of(booking);
        return Ok(new
        {
            canRequest = changes.IsOpen(booking) && !waits,
            adults,
            children,
            latest = latest is null ? null : StayChangeView.From(latest),
            offer = waits ? null : StayOfferView.FromOpen(offer),
            lastOffer = LastOfferView.From(offer, clock.GetUtcNow().UtcDateTime)
        });
    }

    [HttpPost("stay-change/quote")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Quote(StayChangeInput input, CancellationToken ct)
    {
        if (await FindBooking(ct) is not { } booking)
            return LinkInvalid();

        var quote = await changes.QuoteAsync(booking, input.Wish(), ct);
        return Ok(new { quote.PreviousTotal, quote.NewTotal, quote.Currency });
    }

    [HttpPost("stay-change")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> RequestChange(StayChangeInput input, CancellationToken ct) =>
        await FindBooking(ct) is { } booking
            ? Ok(StayChangeView.From(await changes.RequestAsync(booking, input.Wish(), input.ExpectedTotal, ct)))
            : LinkInvalid();

    [HttpPost("stay-change/offer/{offerId:guid}/accept")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> AcceptOffer(Guid offerId, CancellationToken ct)
    {
        if (await FindBooking(ct) is not { } booking)
            return LinkInvalid();

        var answer = await offers.AcceptAsync(booking, offerId, ct);
        return Ok(new { applied = answer.State == GuestStayOfferState.Accepted, change = answer.Change is null ? null : StayChangeView.From(answer.Change) });
    }

    [HttpPost("stay-change/offer/{offerId:guid}/decline")]
    [EnableRateLimiting(RateLimitPolicies.GuestPortalWrite)]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> DeclineOffer(Guid offerId, CancellationToken ct)
    {
        if (await FindBooking(ct) is not { } booking)
            return LinkInvalid();

        await offers.DeclineAsync(booking.OrgId, booking.Id, offerId, ct);
        return NoContent();
    }

    // The dates of a stay that came from a portal are changed there: its guest has no such page here.
    private async Task<Booking?> FindBooking(CancellationToken ct) => Portal.IsDirect
        ? await db.Bookings.AsNoTracking().Include(b => b.Property)
            .SingleOrDefaultAsync(b => b.Id == Portal.BookingId && b.OrgId == Portal.OrgId && b.PropertyId == Portal.PropertyId, ct)
        : null;

    public sealed record StayChangeInput(DateOnly Arrival, DateOnly Departure, [Range(1, 100)] int Adults,
        [MaxLength(100)] int[]? ChildrenAges, decimal? ExpectedTotal)
    {
        internal StayWish Wish() => new(Arrival, Departure, Adults, ChildrenAges ?? []);
    }

    public sealed record StayChangeView(Guid Id, DateOnly Arrival, DateOnly Departure, int Adults, int Children,
        decimal PreviousTotal, decimal NewTotal, string Currency, DateTime CreatedAt, DateTime? ApprovedAt, DateTime? RejectedAt)
    {
        public static StayChangeView From(GuestStayChange change) => new(change.Id, DateOnly.FromDateTime(change.Arrival),
            DateOnly.FromDateTime(change.Departure), change.Adults, change.ChildrenAges.Length, change.OriginalTotal,
            change.ProposedTotal, change.Currency, change.CreatedAt, change.ApprovedAt, change.RejectedAt);
    }

    public sealed record StayOfferView(Guid Id, DateOnly Arrival, DateOnly Departure, int Adults, int Children,
        decimal PreviousTotal, decimal NewTotal, string Currency, DateTime ExpiresAt)
    {
        public static StayOfferView? FromOpen(GuestStayOffer? offer) => offer is { State: GuestStayOfferState.Open, Terms: var terms }
            ? new(offer.Id, terms.Arrival, terms.Departure, terms.Adults, terms.ChildrenAges.Count, terms.PreviousTotal, terms.NewTotal, terms.Currency, terms.ExpiresAt)
            : null;
    }

    public sealed record LastOfferView(Guid Id, string Status, DateTime ClosedAt, DateOnly CheckIn, DateOnly CheckOut, decimal Total, string Currency)
    {
        public static LastOfferView? From(GuestStayOffer? offer, DateTime now) => offer is { ClosedAt: { } closedAt, Terms: var terms } && offer.EndedLately(now)
            ? new(offer.Id, StatusOf(offer.State), closedAt, terms.Arrival, terms.Departure, terms.NewTotal, terms.Currency)
            : null;

        private static string StatusOf(GuestStayOfferState state) => state switch
        {
            GuestStayOfferState.Accepted => "accepted",
            GuestStayOfferState.WaitsForHost => "accepted_to_confirm",
            GuestStayOfferState.Declined => "declined",
            GuestStayOfferState.Expired => "expired",
            GuestStayOfferState.Withdrawn => "withdrawn",
            GuestStayOfferState.Outdated => "unavailable",
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Not the end of an offer."),
        };
    }
}
