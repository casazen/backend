using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed class TouristTaxReceivables(
    AppDbContext db, IStayTouristTaxService tax, ITouristTaxCollectionService collections) : ITouristTaxReceivables
{
    public async Task<TouristTaxReceivablePage> ListAsync(HostScope scope, int offset, CancellationToken ct)
    {
        // Page the candidates before evaluating each current municipal/cantonal quote.
        // A payment does not move the following stays across the page boundary.
        const int size = 25;
        var stays = await db.Bookings.AsNoTracking().InScope(scope)
            .Where(b => b.OrgId == scope.OrgId && b.NoShowAt == null && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status))
            .OrderByDescending(b => b.CheckInDate).ThenBy(b => b.Id)
            .Skip(offset).Take(size + 1)
            .Select(b => new
            {
                b.Id,
                b.BookingCode,
                b.CheckInDate,
                b.CheckOutDate,
                b.Source,
                b.Property.Name,
                Guest = b.Guest == null ? "" : b.Guest.FirstName + " " + b.Guest.LastName,
                Paid = db.StayTouristTaxes.Any(t => t.OrgId == scope.OrgId && t.BookingId == b.Id
                    && t.CollectionStatus == TouristTaxCollectionStatus.PaidAtProperty)
            }).ToListAsync(ct);
        var rows = new List<TouristTaxReceivable>();
        foreach (var stay in stays.Take(size))
        {
            if (stay.Paid)
                continue;
            var quote = await tax.GetAsync(stay.Id, ct);
            if (quote.Stale || quote.MissingRate || quote.Status != TouristTaxQuoteStatus.Calculated
                || quote.CollectorNeeded || quote.Collector != TouristTaxCollector.Host)
                continue;
            var due = await collections.GetForHostAsync(stay.Id, quote, ct);
            if (due.Status != TouristTaxCollectionStatus.ToCollect || due.ToCollect <= 0m || due.RefundDue > 0m)
                continue;
            var verify = TouristTaxCollectorRules.IsChannelBooking(stay.Source)
                && quote.CollectorSource == TouristTaxCollectorSource.Default && due.IncludedInBooking == 0m && due.CollectedAmount == 0m;
            rows.Add(new(stay.Id, BookingCodes.Format(stay.BookingCode), stay.Name, stay.Guest.Trim(),
                stay.CheckInDate, stay.CheckOutDate, due.ToCollect, due.Currency, verify, due.CollectedAmount <= due.RefundedAmount));
        }

        return new(rows, stays.Count > size ? offset + size : null);
    }
}
