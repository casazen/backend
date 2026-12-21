using Casazen.Core.Dashboard.Services;

namespace Casazen.Web.Dashboard.DTOs;

public sealed record HostOverviewToCollectDto(decimal Amount, string Currency, int BookingCount, int OverdueCount, decimal OverdueAmount)
{
    // The tile speaks one currency: with stays in several currencies and none in the one shown, there is nothing to draw.
    public static HostOverviewToCollectDto? Of(HostDashboardMoney money, string currency)
    {
        ArgumentNullException.ThrowIfNull(money);
        var shown = money.Currencies.FirstOrDefault(c => c.Currency == currency);
        if (shown is not null)
            return new(shown.ToCollect.Amount, shown.Currency, shown.ToCollect.BookingCount, shown.ToCollect.OverdueCount, shown.ToCollect.OverdueAmount);
        return money.Currencies.Count == 0 ? new(0m, currency, 0, 0, 0m) : null;
    }
}

public sealed record HostCurrencyRevenueDto(
    string Currency,
    decimal Amount,
    decimal ToCollect,
    int StayCount,
    IReadOnlyList<string> PropertyNames,
    int ToCollectBookingCount,
    decimal ToCollectOverdue,
    int ToCollectOverdueCount)
{
    public static IReadOnlyList<HostCurrencyRevenueDto> Of(HostDashboardMoney money)
    {
        ArgumentNullException.ThrowIfNull(money);
        return money.Currencies
            .Select(c => new HostCurrencyRevenueDto(
                c.Currency, c.Revenue, c.ToCollect.Amount, c.StayCount, c.PropertyNames,
                c.ToCollect.BookingCount, c.ToCollect.OverdueAmount, c.ToCollect.OverdueCount))
            .ToList();
    }
}
