using Casazen.Core.Authorization;
using Casazen.Core.Bookings.Services;
using Casazen.Core.Dashboard.Services;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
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
            cancellationToken);
        return HostDashboardMoneyRules.Build(period, DateOnly.FromDateTime(today), periodStays, dueStays);
    }

    private static async Task<List<HostMoneyStay>> MoneyStaysAsync(IQueryable<Booking> bookings, CancellationToken cancellationToken) =>
        (await bookings
            .Include(b => b.Property)
            .Include(b => b.Payments)
            .AsSplitQuery()
            .ToListAsync(cancellationToken))
        .Select(b => new HostMoneyStay(
            b.Id, b.Property.Name, b.CheckInDate, b.CheckOutDate, b.Source, b.BasePrice, BookingMoney.Summarize(BookingMoney.FactsOf(b))))
        .ToList();
}
