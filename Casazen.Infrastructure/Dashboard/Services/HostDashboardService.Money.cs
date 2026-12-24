using Casazen.Core.Authorization;
using Casazen.Core.Bookings.Services;
using Casazen.Core.Dashboard.Services;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Bookings.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class HostDashboardService
{
    public async Task<HostDashboardMoney> GetMoneyAsync(HostScope scope, HostOverviewQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);

        var today = RomeCalendar.TodayAt(_clock.GetUtcNow());
        var period = PeriodOf(new HostDashboardQuery(query.Kind, query.Month, query.PropertyId, From: query.From, To: query.To), today);
        if (query.PropertyId is { } filtered && !await IsPropertyInScopeAsync(scope, filtered, cancellationToken))
            throw new NotFoundException($"Property {filtered} not found") { MessageKey = "PropertyNotFound" };

        var periodStays = await MoneyStaysAsync(RevenueStays(scope, query.PropertyId, period), cancellationToken);
        var dueStays = await MoneyStaysAsync(
            BookingsInScope(scope, query.PropertyId)
                .Where(StayKpiRules.IsConfirmedStay())
                .Where(StayKpiRules.ArrivesBetween(
                    today.AddDays(-HostDashboardMoneyRules.DueLookbackDays), today.AddDays(HostDashboardMoneyRules.DueAheadDays + 1))),
            cancellationToken,
            scope.OrgId);
        return HostDashboardMoneyRules.Build(period, DateOnly.FromDateTime(today), periodStays, dueStays);
    }

    // The charges beside the booking count only in what is due: the figures of a period stay those of the bookings.
    private async Task<List<HostMoneyStay>> MoneyStaysAsync(IQueryable<Booking> bookings, CancellationToken cancellationToken, Guid? chargesOf = null)
    {
        var stays = await bookings
            .Include(b => b.Property)
            .Include(b => b.Payments)
            .AsSplitQuery()
            .ToListAsync(cancellationToken);
        var charges = chargesOf is { } orgId
            ? await BookingMoneyCharges.OfAsync(db, orgId, stays.Select(b => b.Id).ToList(), cancellationToken)
            : Array.Empty<BookingMoneyCharge>().ToLookup(_ => Guid.Empty);
        return stays.Select(b => new HostMoneyStay(
                b.Id, b.Property.Name, b.CheckInDate, b.CheckOutDate, b.Source, b.BasePrice, BookingMoney.Summarize(BookingMoney.FactsOf(b, charges[b.Id]))))
            .ToList();
    }
}
