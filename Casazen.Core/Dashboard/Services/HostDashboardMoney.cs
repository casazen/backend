using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Core.Dashboard.Services;

public sealed record HostMoneyStay(
    Guid BookingId, string PropertyName, DateTime CheckIn, DateTime CheckOut, BookingSource Source, decimal BasePrice, BookingMoneySummary Money);

public sealed record HostToCollect(decimal Amount, int BookingCount, decimal OverdueAmount, int OverdueCount);

public sealed record HostCurrencyMoney(
    string Currency, decimal Revenue, int StayCount, HostToCollect ToCollect, IReadOnlyList<string> PropertyNames);

public sealed record HostDashboardMoney(DateOnly From, DateOnly To, DateOnly DueFrom, DateOnly DueTo, IReadOnlyList<HostCurrencyMoney> Currencies);

// Amounts in different currencies are never added up. Revenue and «Da incassare» reuse the rules of the KPIs and of the booking, so the tile and the booking never disagree.
public static class HostDashboardMoneyRules
{
    // The guest pays at the latest on arrival: the tile looks at the stays that arrived in the last month or arrive within a week.
    public const int DueLookbackDays = 30;
    public const int DueAheadDays = 7;

    public static HostDashboardMoney Build(
        HostDashboardPeriod period, DateOnly today, IReadOnlyCollection<HostMoneyStay> periodStays, IReadOnlyCollection<HostMoneyStay> dueStays)
    {
        ArgumentNullException.ThrowIfNull(period);
        ArgumentNullException.ThrowIfNull(periodStays);
        ArgumentNullException.ThrowIfNull(dueStays);

        var currencies = periodStays.Select(s => s.Money.Currency).Concat(dueStays.Select(s => s.Money.Currency))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(currency => Of(
                currency,
                periodStays.Where(s => s.Money.Currency == currency).ToList(),
                dueStays.Where(s => s.Money.Currency == currency).ToList(),
                period,
                today))
            .ToList();

        return new HostDashboardMoney(
            DateOnly.FromDateTime(period.From), DateOnly.FromDateTime(period.To),
            today.AddDays(-DueLookbackDays), today.AddDays(DueAheadDays), currencies);
    }

    private static HostCurrencyMoney Of(
        string currency, List<HostMoneyStay> periodStays, List<HostMoneyStay> dueStays, HostDashboardPeriod period, DateOnly today)
    {
        var counted = periodStays.Where(s => StayKpiRules.WithNightsIn([Revenue(s)], period.From, period.To).Any()).ToList();
        var due = dueStays.Where(s => s.Money.ToCollectFromGuest > 0m).ToList();
        var overdue = due.Where(s => DateOnly.FromDateTime(s.CheckIn) < today).ToList();
        return new HostCurrencyMoney(
            currency,
            StayKpiRules.RevenueOf(counted.Select(Revenue), period.From, period.To),
            counted.Count,
            new HostToCollect(Round(due.Sum(s => s.Money.ToCollectFromGuest)), due.Count, Round(overdue.Sum(s => s.Money.ToCollectFromGuest)), overdue.Count),
            counted.Select(s => s.PropertyName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList());
    }

    private static HostRevenueStay Revenue(HostMoneyStay stay) => new(stay.BasePrice, stay.CheckIn, stay.CheckOut, stay.Source);

    private static decimal Round(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);
}
