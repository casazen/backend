using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// Guest rows, completion and the outbox entry are committed together. Save the first reliable
/// assessment, never a receipt, arrival or external submission. Redelivery uses the current stay.
/// </summary>
public sealed class SubmittedCheckInTaxHandler(
    AppDbContext db,
    IStayTouristTaxService tax,
    ITouristTaxCollectionService collection) : IEventHandler<DomainEvent>
{
    public async Task HandleAsync(DomainEvent domainEvent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        if (domainEvent.Type != DomainEventType.StayGuestsChanged || domainEvent.OrgId == Guid.Empty)
            return;

        var id = domainEvent.EntityId;
        var org = domainEvent.OrgId;
        var submitted = await db.Bookings.AnyAsync(b =>
            b.Id == id && b.OrgId == org && b.NoShowAt == null
            && (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn)
            && b.NumberOfGuests > 0
            && db.StayGuests.Count(g => g.OrgId == org && g.BookingId == id && g.DataSource == StayGuestDataSource.GuestPortal) >= b.NumberOfGuests
            && db.GuestCheckInSessions.Any(s => s.OrgId == org && s.BookingId == id
                && s.CompletedAt != null
                && (s.Status == GuestCheckInSessionStatus.Completo || s.Status == GuestCheckInSessionStatus.AlloggiatiInviato)), ct);
        if (!submitted)
            return;

        var view = await tax.GetAsync(id, ct);
        if (view.Status != TouristTaxQuoteStatus.Calculated || view.Total is null || view.MissingRate
            || view.CollectorNeeded || view.Collector is null || view.Stale)
            return;

        if (view.ConfirmedAt is null)
            await tax.ConfirmAsync(id, "system:guest-checkin", ct);
        // Retry reconciliation even if an earlier delivery persisted the calculation before failing.
        await collection.ReconcileAfterChangeAsync(id, ct);
    }
}
