using Casazen.Core.Agents.Contracts;
using Casazen.Core.GuestPortal.Contracts;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Checks;

/// <summary>
/// The offer of other dates has its answer: the guest accepted, refused or let it end. It waits while the offer is open and looks again when it ends. Without an offer there is
/// nothing to wait for.
/// </summary>
public sealed class StayOfferAnsweredCheck(AppDbContext db, IGuestStayOffers offers) : IAgentGoalCheck
{
    public const string Name = "stays.answered";

    public string Code => Name;

    public async Task<AgentCheckResult> EvaluateAsync(AgentCheckContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Subject.BookingId is not { } bookingId || !await db.Bookings.AsNoTracking().AnyAsync(booking => booking.Id == bookingId && booking.OrgId == context.OrgId, ct))
            return AgentCheckResult.No(StayToolCodes.BookingNotFound);
        if (await offers.LatestAsync(context.OrgId, bookingId, ct) is not { } offer)
            return AgentCheckResult.Yes(StayToolCodes.NothingOffered);

        var evidence = StayChangeDesk.Evidence(bookingId);
        return offer.State switch
        {
            GuestStayOfferState.Open => AgentCheckResult.NotYet(StayToolCodes.WaitingForGuest) with { Evidence = evidence, LookAgainAt = offer.Terms.ExpiresAt },
            GuestStayOfferState.WaitsForHost => AgentCheckResult.NotYet(StayToolCodes.WaitingForHost) with { Evidence = evidence },
            GuestStayOfferState.Accepted => AgentCheckResult.Yes(StayToolCodes.OfferAccepted) with { Evidence = evidence },
            GuestStayOfferState.Declined => AgentCheckResult.Yes(StayToolCodes.OfferDeclined) with { Evidence = evidence },
            _ => AgentCheckResult.Yes(StayToolCodes.OfferEnded) with { Evidence = evidence },
        };
    }
}

/// <summary>The guest accepted and the booking has the new dates.</summary>
public sealed class StayUpdatedCheck(AppDbContext db, IGuestStayOffers offers) : IAgentGoalCheck
{
    public const string Name = "stays.updated";

    public string Code => Name;

    public async Task<AgentCheckResult> EvaluateAsync(AgentCheckContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var stay = context.Subject.BookingId is { } bookingId
            ? await db.Bookings.AsNoTracking().Where(booking => booking.Id == bookingId && booking.OrgId == context.OrgId).Select(booking => new { booking.Id, booking.CheckInDate, booking.CheckOutDate }).FirstOrDefaultAsync(ct)
            : null;
        if (stay is null)
            return AgentCheckResult.No(StayToolCodes.BookingNotFound);
        if (await offers.LatestAsync(context.OrgId, stay.Id, ct) is not { } offer)
            return AgentCheckResult.NotYet(StayToolCodes.NothingOffered);

        var evidence = StayChangeDesk.Evidence(stay.Id);
        if (offer.State is GuestStayOfferState.Open)
            return AgentCheckResult.NotYet(StayToolCodes.WaitingForGuest) with { Evidence = evidence, LookAgainAt = offer.Terms.ExpiresAt };
        if (offer.State is GuestStayOfferState.WaitsForHost)
            return AgentCheckResult.NotYet(StayToolCodes.WaitingForHost) with { Evidence = evidence };

        var written = offer.State == GuestStayOfferState.Accepted
            && DateOnly.FromDateTime(stay.CheckInDate) == offer.Terms.Arrival && DateOnly.FromDateTime(stay.CheckOutDate) == offer.Terms.Departure;
        return (written ? AgentCheckResult.Yes(StayToolCodes.OfferAccepted) : AgentCheckResult.No(offer.State == GuestStayOfferState.Declined ? StayToolCodes.OfferDeclined : StayToolCodes.OfferEnded)) with
        {
            Evidence = evidence,
        };
    }
}
