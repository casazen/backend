using Casazen.Core.Authorization;
using Casazen.Core.Bookings.Services;
using Casazen.Core.Payments.Contracts;
using Casazen.Core.Payments.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Payments.Services;

public sealed class PaymentReceivablesService(AppDbContext db, TimeProvider timeProvider) : IPaymentReceivablesService
{
    public async Task<PaymentReceivableList> ListAsync(HostScope scope, PaymentReceivableQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);

        var nowUtc = timeProvider.GetUtcNow().UtcDateTime;
        var since = timeProvider.TodayInRome().AddDays(-PaymentReceivableRules.LookbackDays);
        var bookings = db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == scope.OrgId)
            .InScope(scope)
            .Where(StayKpiRules.IsConfirmedStay())
            .Where(b => b.CheckInDate >= since);
        if (query.PropertyId is { } propertyId)
            bookings = bookings.Where(b => b.PropertyId == propertyId);

        var found = await bookings
                .Include(b => b.Property)
                .Include(b => b.Guest)
                .Include(b => b.Payments)
                .AsSplitQuery()
                .ToListAsync(cancellationToken);
        var charges = await BookingMoneyCharges.OfAsync(db, scope.OrgId, found.Select(b => b.Id).ToList(), cancellationToken);
        var stays = found.Select(b => new PaymentReceivableStay(
                b.Id,
                BookingCodes.Format(b.BookingCode),
                b.PropertyId,
                b.Property.Name,
                b.Property.Timezone,
                b.Guest is null ? string.Empty : $"{b.Guest.FirstName} {b.Guest.LastName}".Trim(),
                b.CheckInDate,
                b.CheckOutDate,
                b.PaymentLinkSentAt,
                BookingMoney.Summarize(BookingMoney.FactsOf(b, charges[b.Id]))));

        var all = PaymentReceivableRules.Build(stays, nowUtc);
        var receivables = PaymentReceivableRules.Filter(all, query.Filter).ToList();
        var page = receivables.Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToList();
        return new PaymentReceivableList(
            page, receivables.Count, query.Page, query.PageSize, PaymentReceivableRules.Totals(receivables), PaymentReceivableRules.Counts(all));
    }
}
