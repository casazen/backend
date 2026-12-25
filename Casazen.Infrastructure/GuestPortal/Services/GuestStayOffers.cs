using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Core.GuestPortal.Events;
using Casazen.Core.Services;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.GuestPortal.Services;

public sealed class GuestStayOffers(
    AppDbContext db,
    IGuestStayChangeService changes,
    IHostBookingService bookings,
    GuestStayOfferNotice notice,
    GuestPortalHostNotifications hosts,
    IAgentAccess access,
    IDomainEventRecorder domainEvents,
    IFeatureFlags featureFlags,
    TimeProvider clock) : IGuestStayOffers
{
    private static readonly TimeSpan Longest = TimeSpan.FromHours(24);
    private static readonly TimeSpan Shortest = TimeSpan.FromHours(1);
    private static readonly DomainEventType[] StayMoments =
        [DomainEventType.BookingModified, DomainEventType.BookingCancelled, DomainEventType.CheckInCompleted, DomainEventType.BookingNoShowMarked];

    public async Task<GuestStayOffer?> LatestAsync(Guid orgId, Guid bookingId, CancellationToken ct)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.AgentEngine))
            return null;

        var prefix = Prefix(bookingId);
        var made = await db.OutboxEvents.AsNoTracking()
            .Where(e => e.OrgId == orgId && e.DedupKey != null && e.DedupKey.StartsWith(prefix)
                        && e.EventType == DomainEventType.GuestStayOfferMade && e.EntityId == bookingId)
            .OrderByDescending(e => e.OccurredAt)
            .Select(e => new { e.PayloadJson, e.OccurredAt })
            .FirstOrDefaultAsync(ct);
        if (made is null)
            return null;

        var terms = Read<GuestStayOfferMadePayload>(made.PayloadJson);
        var (state, closedAt) = await StateAsync(orgId, terms, made.OccurredAt, ct);
        return new GuestStayOffer(terms, made.OccurredAt, state) { ClosedAt = closedAt };
    }

    public async Task<DateTime?> EndsAtAsync(Booking booking, StayWish wish, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(booking);
        ArgumentNullException.ThrowIfNull(wish);

        var house = await HouseAsync(booking, ct);
        var times = await AgreedStayTimes.ForBookingAsync(db, booking.OrgId, booking.Id, house.CheckInFrom, house.CheckOutBy, ct);
        var first = GuestStayChangeService.Midnight(wish.Arrival) < booking.CheckInDate ? GuestStayChangeService.Midnight(wish.Arrival) : booking.CheckInDate;
        var arrival = times.ArrivalUtc(first, house.Timezone);
        var now = clock.GetUtcNow().UtcDateTime;
        var end = arrival < now + Longest ? arrival : now + Longest;
        return end - now < Shortest ? null : end;
    }

    public Task<bool> CanReachAsync(Booking booking, CancellationToken ct) => notice.CanReachAsync(booking, ct);

    public async Task<GuestStayOffer> MakeAsync(Booking booking, StayWish wish, BookingEditQuote quote, Guid offerId, string userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(booking);
        ArgumentNullException.ThrowIfNull(wish);
        ArgumentNullException.ThrowIfNull(quote);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        if (!await IsMadeAsync(booking, offerId, ct))
        {
            var end = await EndsAtAsync(booking, wish, ct) ?? throw Ended();
            domainEvents.Record(
                DomainEventType.GuestStayOfferMade,
                booking.Id,
                new GuestStayOfferMadePayload(
                    booking.Id, booking.PropertyId, offerId,
                    DateOnly.FromDateTime(booking.CheckInDate), DateOnly.FromDateTime(booking.CheckOutDate), booking.NumberOfGuests, booking.NumberOfChildren,
                    wish.Arrival, wish.Departure, wish.Adults, [.. wish.ChildrenAges],
                    quote.PreviousTotal, quote.NewTotal, quote.Currency, quote.Action, quote.Amount, end, userId),
                Key(booking.Id, offerId),
                booking.OrgId);
            await SaveOnceAsync(ct);
        }

        var offer = await LatestAsync(booking.OrgId, booking.Id, ct);
        if (offer is null || offer.Id != offerId || offer.State != GuestStayOfferState.Open)
            throw Ended();

        await notice.SendAsync(booking, offer, (await HouseAsync(booking, ct)).Timezone, ct);
        return offer;
    }

    public async Task<GuestStayOfferAnswer> AcceptAsync(Booking booking, Guid offerId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(booking);

        var offer = await LatestAsync(booking.OrgId, booking.Id, ct);
        if (offer is null || offer.Id != offerId || offer.State is not (GuestStayOfferState.Open or GuestStayOfferState.Accepted or GuestStayOfferState.WaitsForHost))
            throw Ended();

        var change = await ChangeAsync(booking.OrgId, offerId, ct);
        if (offer.State == GuestStayOfferState.Accepted)
            return new GuestStayOfferAnswer(offer.State, change);

        if (await QuoteAgainAsync(booking, offer, ct) is not { } quote)
            return new GuestStayOfferAnswer(GuestStayOfferState.Accepted, await ChangeAsync(booking.OrgId, offerId, ct));

        change ??= await WriteAcceptedAsync(booking, offer, quote, ct);
        if (change.ApprovedAt is not null)
            return new GuestStayOfferAnswer(GuestStayOfferState.Accepted, change);

        var mayMoveMoney = MoneyIsAgreed(offer.Terms, quote) && await access.CanAsync(booking.OrgId, offer.Terms.OfferedBy, "payment.write", booking.PropertyId, ct);
        if ((quote.Action == BookingSettlementAction.None || mayMoveMoney)
            && await access.CanAsync(booking.OrgId, offer.Terms.OfferedBy, "booking.write", booking.PropertyId, ct)
            && await ApplyAsync(booking, offer, change, mayMoveMoney))
        {
            await hosts.NotifyAsync(booking.OrgId, booking.PropertyId, booking.Id, offerId, IGuestStayOffers.AcceptedNotification, "booking.write", CancellationToken.None);
            return new GuestStayOfferAnswer(GuestStayOfferState.Accepted, await ChangeAsync(booking.OrgId, offerId, CancellationToken.None));
        }

        await LeaveToHostAsync(booking, change);
        return new GuestStayOfferAnswer(GuestStayOfferState.WaitsForHost, change);
    }

    public Task DeclineAsync(Guid orgId, Guid bookingId, Guid offerId, CancellationToken ct) => CloseOpenAsync(orgId, bookingId, offerId, GuestStayOfferState.Declined, ct);

    public Task WithdrawAsync(Guid orgId, Guid bookingId, Guid offerId, CancellationToken ct) => CloseOpenAsync(orgId, bookingId, offerId, GuestStayOfferState.Withdrawn, ct);

    private async Task CloseOpenAsync(Guid orgId, Guid bookingId, Guid offerId, GuestStayOfferState outcome, CancellationToken ct)
    {
        var offer = await LatestAsync(orgId, bookingId, ct);
        if (offer is not null && offer.Id == offerId && offer.State == outcome)
            return;
        if (offer is null || offer.Id != offerId || offer.State != GuestStayOfferState.Open)
            throw Ended();

        await CloseAsync(orgId, offer, outcome, ct);
    }

    private async Task<(GuestStayOfferState State, DateTime? ClosedAt)> StateAsync(Guid orgId, GuestStayOfferMadePayload terms, DateTime madeAt, CancellationToken ct)
    {
        var answered = await AnsweredAsync(orgId, terms.OfferId, ct);
        if (answered is { State: GuestStayOfferState.Accepted })
            return answered.Value;

        var closedKey = ClosedKey(terms.BookingId, terms.OfferId);
        var closed = await db.OutboxEvents.AsNoTracking()
            .Where(e => e.OrgId == orgId && e.DedupKey == closedKey)
            .Select(e => new { e.PayloadJson, e.OccurredAt })
            .FirstOrDefaultAsync(ct);
        if (closed is not null)
            return (Read<GuestStayOfferClosedPayload>(closed.PayloadJson).State, closed.OccurredAt);
        if (answered is { } given)
            return given;

        var over = clock.GetUtcNow().UtcDateTime >= terms.ExpiresAt;
        var stay = await db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == terms.BookingId && b.OrgId == orgId, ct);
        if (stay is not null && changes.IsOpen(stay)
            && DateOnly.FromDateTime(stay.CheckInDate) == terms.OriginalArrival && DateOnly.FromDateTime(stay.CheckOutDate) == terms.OriginalDeparture
            && stay.NumberOfGuests == terms.OriginalGuests && stay.NumberOfChildren == terms.OriginalChildren)
        {
            return over ? (GuestStayOfferState.Expired, terms.ExpiresAt) : (GuestStayOfferState.Open, null);
        }

        // The other half of a double click may have changed the stay since the answer was read: its yes was written before.
        if (await AnsweredAsync(orgId, terms.OfferId, ct) is { } meanwhile)
            return meanwhile;

        // The guest who arrives, or a change made later, does not rewrite how an offer without an answer ended: by then its time was already up.
        var changedAt = await StayChangedAtAsync(orgId, terms, madeAt, stay?.NumberOfChildren != terms.OriginalChildren, ct);
        if (over && (changedAt is null || changedAt >= terms.ExpiresAt))
            return (GuestStayOfferState.Expired, terms.ExpiresAt);

        return (GuestStayOfferState.Outdated, changedAt ?? (stay?.UpdatedAt > madeAt ? stay.UpdatedAt : madeAt));
    }

    private async Task<(GuestStayOfferState State, DateTime? ClosedAt)?> AnsweredAsync(Guid orgId, Guid offerId, CancellationToken ct)
    {
        var answer = await db.GuestStayChanges.AsNoTracking()
            .Where(change => change.Id == offerId && change.OrgId == orgId)
            .Select(change => new { change.CreatedAt, change.ApprovedAt, change.RejectedAt })
            .FirstOrDefaultAsync(ct);
        return answer switch
        {
            null => null,
            { ApprovedAt: { } approvedAt } => (GuestStayOfferState.Accepted, approvedAt),
            { RejectedAt: { } rejectedAt } => (GuestStayOfferState.Withdrawn, rejectedAt),
            _ => (GuestStayOfferState.WaitsForHost, answer.CreatedAt),
        };
    }

    // An event tells the dates and the number of guests, and not how many of them are children.
    private async Task<DateTime?> StayChangedAtAsync(Guid orgId, GuestStayOfferMadePayload terms, DateTime madeAt, bool otherChildren, CancellationToken ct)
    {
        var moments = await db.OutboxEvents.AsNoTracking()
            .Where(e => e.OrgId == orgId && e.DedupKey != null && e.EntityId == terms.BookingId && StayMoments.Contains(e.EventType) && e.OccurredAt >= madeAt)
            .OrderBy(e => e.OccurredAt)
            .Select(e => new { e.EventType, e.PayloadJson, e.OccurredAt })
            .ToListAsync(ct);
        return moments.FirstOrDefault(moment => moment.EventType != DomainEventType.BookingModified || otherChildren
            || IsAnotherStay(Read<BookingEventPayload>(moment.PayloadJson), terms))?.OccurredAt;
    }

    private static bool IsAnotherStay(BookingEventPayload stay, GuestStayOfferMadePayload terms) =>
        stay.CheckIn != terms.OriginalArrival || stay.CheckOut != terms.OriginalDeparture || stay.Changes?.GuestsWere is not null;

    // The guest said yes to one price for those nights: with another one, or without the nights, the offer is over and the guest is told. Null when the other half of a double click
    // has just changed the stay: the price it finds is the one of this very offer.
    private async Task<BookingEditQuote?> QuoteAgainAsync(Booking booking, GuestStayOffer offer, CancellationToken ct)
    {
        BookingEditQuote quote;
        try
        {
            quote = await changes.QuoteAsync(booking, WishOf(offer.Terms), ct);
        }
        catch (DomainConflictException ex) when (ex.Code == BookingErrorCodes.DatesUnavailable)
        {
            if (await IsAppliedAsync(booking.OrgId, offer.Id, ct))
                return null;

            await CloseAsync(booking.OrgId, offer, GuestStayOfferState.Outdated, ct);
            throw;
        }

        if (quote.PreviousTotal == offer.Terms.PreviousTotal && quote.NewTotal == offer.Terms.NewTotal && quote.Currency == offer.Terms.Currency)
            return quote;
        if (await IsAppliedAsync(booking.OrgId, offer.Id, ct))
            return null;

        await CloseAsync(booking.OrgId, offer, GuestStayOfferState.Outdated, ct);
        throw Ended();
    }

    private async Task<bool> IsAppliedAsync(Guid orgId, Guid offerId, CancellationToken ct) => await ChangeAsync(orgId, offerId, ct) is { ApprovedAt: not null };

    private async Task<GuestStayChange> WriteAcceptedAsync(Booking booking, GuestStayOffer offer, BookingEditQuote quote, CancellationToken ct)
    {
        var change = GuestStayChangeService.Draft(booking, WishOf(offer.Terms), quote, clock.GetUtcNow().UtcDateTime);
        change.Id = offer.Id;
        db.GuestStayChanges.Add(change);
        try
        {
            await db.SaveChangesAsync(ct);
            return change;
        }
        catch (DbUpdateException error) when (GuestStayChangeService.IsAnotherWaiting(error))
        {
            db.ChangeTracker.Clear();
            return await ChangeAsync(booking.OrgId, offer.Id, ct) ?? throw GuestStayChangeService.AlreadyWaiting();
        }
        catch (DbUpdateException error) when (OrgTeamAccess.IsUniqueViolation(error, null))
        {
            db.ChangeTracker.Clear();
            return await ChangeAsync(booking.OrgId, offer.Id, ct) ?? throw Ended();
        }
    }

    private async Task<bool> ApplyAsync(Booking booking, GuestStayOffer offer, GuestStayChange change, bool mayMoveMoney)
    {
        try
        {
            // Not cancellable: money may already have moved.
            await bookings.UpdateAsync(HostBookingUpdate.ForGuestChange(change, offer.Terms.OfferedBy, mayMoveMoney), CancellationToken.None);
            return true;
        }
        catch (DomainForbiddenException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
        catch (DomainConflictException ex) when (ex.Code is BookingErrorCodes.DatesUnavailable or "guest_stay_change_stale")
        {
            db.ChangeTracker.Clear();
            await CloseAsync(booking.OrgId, offer, GuestStayOfferState.Outdated, CancellationToken.None);
            var now = clock.GetUtcNow().UtcDateTime;
            await db.GuestStayChanges.Where(c => c.Id == offer.Id && c.ApprovedAt == null && c.RejectedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.RejectedAt, now), CancellationToken.None);
            throw;
        }
        catch (DomainException)
        {
            // The offer still holds (a payment in progress, for one): the guest can say yes again in a moment, and nothing waits for the host meanwhile.
            db.ChangeTracker.Clear();
            await db.GuestStayChanges.Where(c => c.Id == offer.Id && c.ApprovedAt == null).ExecuteDeleteAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task LeaveToHostAsync(Booking booking, GuestStayChange change)
    {
        var key = $"guest-stay-change:{change.Id}";
        if (!await db.OutboxEvents.AsNoTracking().AnyAsync(e => e.OrgId == booking.OrgId && e.DedupKey == key))
        {
            GuestStayChangeService.AskHost(domainEvents, booking, change.Id);
            await SaveOnceAsync(CancellationToken.None);
        }

        await hosts.NotifyAsync(booking.OrgId, booking.PropertyId, booking.Id, change.Id, IGuestStayChangeService.RequestedNotification, "booking.write", CancellationToken.None);
    }

    private async Task CloseAsync(Guid orgId, GuestStayOffer offer, GuestStayOfferState state, CancellationToken ct)
    {
        domainEvents.Record(
            DomainEventType.GuestStayOfferClosed,
            offer.Terms.BookingId,
            new GuestStayOfferClosedPayload(offer.Terms.BookingId, offer.Terms.PropertyId, offer.Id, state),
            ClosedKey(offer.Terms.BookingId, offer.Id),
            orgId);
        await SaveOnceAsync(ct);
    }

    private async Task SaveOnceAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException error) when (OrgTeamAccess.IsUniqueViolation(error, OutboxEvent.DedupIndexName))
        {
            db.ChangeTracker.Clear();
        }
    }

    private Task<bool> IsMadeAsync(Booking booking, Guid offerId, CancellationToken ct)
    {
        var key = Key(booking.Id, offerId);
        return db.OutboxEvents.AsNoTracking().AnyAsync(e => e.OrgId == booking.OrgId && e.DedupKey == key, ct);
    }

    private Task<GuestStayChange?> ChangeAsync(Guid orgId, Guid offerId, CancellationToken ct) =>
        db.GuestStayChanges.AsNoTracking().FirstOrDefaultAsync(change => change.Id == offerId && change.OrgId == orgId, ct);

    private Task<House> HouseAsync(Booking booking, CancellationToken ct) =>
        db.Properties.AsNoTracking()
            .Where(property => property.Id == booking.PropertyId && property.OrgId == booking.OrgId)
            .Select(property => new House(property.CheckInFrom, property.CheckOutBy, property.Timezone))
            .FirstAsync(ct);

    // What the person agreed to is a refund up to that amount. Money the guest pays is agreed by the guest, with the new total.
    private static bool MoneyIsAgreed(GuestStayOfferMadePayload terms, BookingEditQuote quote) =>
        quote.Action != BookingSettlementAction.Refund || (terms.Money == BookingSettlementAction.Refund && quote.Amount <= terms.MoneyAmount);

    private static StayWish WishOf(GuestStayOfferMadePayload terms) => new(terms.Arrival, terms.Departure, terms.Adults, terms.ChildrenAges);

    private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json) ?? throw new InvalidOperationException("An event of a stay was written without its content.");

    private static string Prefix(Guid bookingId) => $"guest-stay-offer:{bookingId:N}:";

    internal static string Key(Guid bookingId, Guid offerId) => $"{Prefix(bookingId)}{offerId:N}";

    private static string ClosedKey(Guid bookingId, Guid offerId) => $"guest-stay-offer-closed:{bookingId:N}:{offerId:N}";

    private static DomainConflictException Ended() => new("guest_stay_offer_ended", "GuestStayOfferEnded");

    private sealed record House(TimeOnly? CheckInFrom, TimeOnly? CheckOutBy, string Timezone);
}
