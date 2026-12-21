using Casazen.Core.Entities.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.GuestPortal;

public static class GuestExtraFiscalPayment
{
    internal static void RecordDeparture(AppDbContext db, GuestHostExtraOrder order, DateTime at)
    {
        if (order.AgreedCalendar == GuestHostExtraCalendar.LateCheckOut && order.AgreedTime != null
            && order.Status is GuestHostExtraStatus.Paid or GuestHostExtraStatus.Fulfilled)
            DomainEventRecorder.Add(db, order.OrgId, DomainEventType.LateCheckoutConfirmed, order.BookingId,
                new { order.BookingId, order.Id }, at, $"late-checkout:{order.Id:N}");
    }

    public static async Task SavePaidAsync(AppDbContext db, GuestHostExtraOrder order, CancellationToken ct)
    {
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.FiscalDocumentBooking, order.BookingId.ToString("N")));
        if (order.Status is not (GuestHostExtraStatus.Paid or GuestHostExtraStatus.Fulfilled))
        {
            order.SupplementToDocumentId = await db.FiscalDocuments.AsNoTracking()
                .Where(d => d.OrgId == order.OrgId && d.BookingId == order.BookingId &&
                    d.Purpose == FiscalDocumentPurpose.GuestStay && d.Source == FiscalDocumentSource.CasaZen &&
                    d.Status == FiscalDocumentStatus.Issued && !d.CreditedInFull &&
                    (d.Kind == FiscalDocumentKind.Invoice || d.Kind == FiscalDocumentKind.Receipt) &&
                    db.OrgFiscalIssuerProfiles.Any(p => p.Id == d.IssuerProfileId && p.OrgId == order.OrgId && p.PropertyOwnerId == null))
                .OrderByDescending(d => d.ForAgencyServices).ThenByDescending(d => d.CreatedAt)
                .Select(d => (Guid?)d.Id).FirstOrDefaultAsync(ct);
            order.Status = GuestHostExtraStatus.Paid;
            order.PaidAt ??= DateTime.UtcNow;
            RecordDeparture(db, order, order.PaidAt.Value);
            await db.SaveChangesAsync(ct);
        }
        if (transaction is not null) await transaction.CommitAsync(ct);
    }
}
