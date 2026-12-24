using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Core.Dashboard.Reports;

/// <param name="Price">What the guest pays without the tourist tax (<see cref="OwnerLedgerRules.GrossOfStay"/>).</param>
/// <param name="HasPrice">
/// False for a stay whose price nobody told CasaZen (an iCal import): its nights are sold, but they would lower the average rate, so they stay out of it.
/// </param>
/// <param name="CreatedAt">When the booking was made; for an imported one, when it reached CasaZen.</param>
public sealed record ReportStay(
    Guid Id,
    Guid PropertyId,
    BookingSource Source,
    decimal Price,
    bool HasPrice,
    DateTime CheckIn,
    DateTime CheckOut,
    DateTime CreatedAt,
    DateTime? CancelledAt = null)
{
    public int Nights => Math.Max(0, (CheckOut.Date - CheckIn.Date).Days);

    public int NightsIn(DateTime from, DateTime to)
    {
        var first = CheckIn.Date > from.Date ? CheckIn.Date : from.Date;
        var last = CheckOut.Date < to.Date ? CheckOut.Date : to.Date;
        return Math.Max(0, (last - first).Days);
    }

    public decimal RevenueIn(DateTime from, DateTime to) => StayKpiRules.RevenueInPeriod(Price, CheckIn, CheckOut, from, to);
}

/// <param name="Sold">Nights of confirmed stays and nights a channel's calendar holds.</param>
/// <param name="Held">Nights of a request or a checkout still pending: not sold, not free either.</param>
/// <param name="Closed">Nights the host closed and nobody took: not available.</param>
/// <param name="Since"><see cref="ReportSuiteProperty.Since"/>.</param>
public sealed record ReportPropertyNights(
    Guid PropertyId, IReadOnlySet<DateTime> Sold, IReadOnlySet<DateTime> Held, IReadOnlySet<DateTime> Closed, DateTime Since)
{
    public int DaysIn(DateTime from, DateTime to) => Math.Max(0, (to - (Since > from ? Since : from)).Days);

    public bool IsFree(DateTime night) => night >= Since && !Sold.Contains(night) && !Held.Contains(night) && !Closed.Contains(night);
}

public sealed record ReportFigures(
    int SoldNights,
    int AvailableNights,
    int ClosedNights,
    decimal Revenue,
    int StayCount,
    int StayNights,
    int PricedNights,
    int PricedStays)
{
    public int UnpricedStays => StayCount - PricedStays;

    public decimal? OccupancyRate => AvailableNights > 0 ? (decimal)SoldNights / AvailableNights : null;

    public decimal? Adr => HostPerformanceRules.Adr(Revenue, PricedNights);

    public decimal? RevPar => HostPerformanceRules.RevPar(Revenue, AvailableNights);
}

/// <summary>The one calculation of nights and revenue of Report: every view asks here, so two views never give two numbers for the same thing.</summary>
public static class StayNights
{
    public static ReportFigures FiguresOf(
        IEnumerable<ReportStay> stays, IEnumerable<ReportPropertyNights> nights, DateTime from, DateTime to)
    {
        ArgumentNullException.ThrowIfNull(stays);
        ArgumentNullException.ThrowIfNull(nights);

        int count = 0, stayNights = 0, pricedNights = 0, pricedStays = 0;
        var revenue = 0m;
        foreach (var stay in stays)
        {
            var inside = stay.NightsIn(from, to);
            if (inside == 0)
                continue;
            count++;
            stayNights += inside;
            if (!stay.HasPrice)
                continue;
            pricedStays++;
            pricedNights += inside;
            revenue += stay.RevenueIn(from, to);
        }

        int sold = 0, closed = 0, available = 0;
        foreach (var property in nights)
        {
            sold += property.Sold.Count(night => night >= from && night < to);
            var shut = property.Closed.Count(night => night >= from && night < to && night >= property.Since);
            closed += shut;
            available += property.DaysIn(from, to) - shut;
        }

        return new ReportFigures(sold, available, closed, Money(revenue), count, stayNights, pricedNights, pricedStays);
    }

    /// <summary>The figures of each window. The revenue of the windows adds up to the revenue of all of them together, to the cent.</summary>
    public static IReadOnlyList<ReportFigures> FiguresByWindow(
        IReadOnlyCollection<ReportStay> stays,
        IReadOnlyCollection<ReportPropertyNights> nights,
        IReadOnlyList<(DateTime From, DateTime To)> windows)
    {
        ArgumentNullException.ThrowIfNull(windows);

        var figures = new List<ReportFigures>(windows.Count);
        decimal running = 0m, handedOut = 0m;
        foreach (var (from, to) in windows)
        {
            running += stays.Where(stay => stay.HasPrice).Sum(stay => stay.RevenueIn(from, to));
            var target = Money(running);
            figures.Add(FiguresOf(stays, nights, from, to) with { Revenue = target - handedOut });
            handedOut = target;
        }

        return figures;
    }

    public static decimal Money(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);
}
