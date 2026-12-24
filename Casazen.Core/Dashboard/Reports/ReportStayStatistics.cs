using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.Utilities;

namespace Casazen.Core.Dashboard.Reports;

public static class ReportStayStatistics
{
    /// <summary>
    /// Averages of whole stays, also of the nights outside the period: half a stay has no value and no length of its own. The time in advance is of the
    /// bookings from the site only, the ones whose day CasaZen knows.
    /// </summary>
    public static ReportStayAverages AveragesOf(IReadOnlyCollection<ReportStay> stays)
    {
        ArgumentNullException.ThrowIfNull(stays);

        var priced = stays.Where(stay => stay.HasPrice).ToList();
        var leads = stays
            .Where(stay => stay.Source == BookingSource.Direct)
            .Select(stay => (decimal)Math.Max(0, (stay.CheckIn.Date - RomeCalendar.DateInRome(stay.CreatedAt).ToDateTime(TimeOnly.MinValue)).Days))
            .ToList();
        return new ReportStayAverages(
            priced.Count > 0 ? StayNights.Money(priced.Average(stay => stay.Price)) : null,
            stays.Count > 0 ? Math.Round(stays.Average(stay => (decimal)stay.Nights), 1) : null,
            leads.Count > 0 ? Math.Round(leads.Average(), 0) : null,
            leads.Count);
    }

    /// <summary>Friday and Saturday nights, or the other five; <see cref="ReportWeekPart.PointValue"/> is what one more point of occupancy would bring.</summary>
    public static ReportWeekPart WeekPartOf(
        IReadOnlyCollection<ReportStay> stays, IReadOnlyCollection<ReportPropertyNights> nights, HostDashboardPeriod period, bool weekend)
    {
        ArgumentNullException.ThrowIfNull(stays);
        ArgumentNullException.ThrowIfNull(nights);
        ArgumentNullException.ThrowIfNull(period);

        bool Counts(DateTime night) => (night.DayOfWeek is DayOfWeek.Friday or DayOfWeek.Saturday) == weekend;

        var revenue = 0m;
        var priced = 0;
        foreach (var stay in stays.Where(stay => stay.HasPrice && stay.Nights > 0))
        {
            var inside = PropertyOccupancy.NightsIn(stay.CheckIn, stay.CheckOut, period.From, period.To).Count(Counts);
            priced += inside;
            revenue += stay.Price * inside / stay.Nights;
        }

        var days = PropertyOccupancy.NightsIn(period.From, period.To, period.From, period.To).Where(Counts).ToList();
        var sold = nights.Sum(property => property.Sold.Count(Counts));
        var available = nights.Sum(property => days.Count(day => day >= property.Since && !property.Closed.Contains(day)));
        var adr = HostPerformanceRules.Adr(revenue, priced);
        return new ReportWeekPart(
            sold, available, available > 0 ? (decimal)sold / available : null, adr, adr is { } rate ? StayNights.Money(available * rate / 100m) : null);
    }

    /// <summary>A stay made and cancelled in the same days counts on both sides, so the balance is what the days really left.</summary>
    public static IReadOnlyList<ReportPickupRow> PickupOf(
        IReadOnlyCollection<ReportStay> stays, IReadOnlyList<ReportSuiteProperty> properties, DateTime sinceUtc)
    {
        ArgumentNullException.ThrowIfNull(stays);
        ArgumentNullException.ThrowIfNull(properties);

        var of = stays.ToLookup(stay => stay.PropertyId);
        return properties
            .Where(property => of.Contains(property.Id))
            .Select(property =>
            {
                var made = of[property.Id].Where(stay => stay.CreatedAt >= sinceUtc).ToList();
                var lost = of[property.Id].Where(stay => stay.CancelledAt >= sinceUtc).ToList();
                return new ReportPickupRow(
                    property.Id, property.Name, made.Sum(s => s.Nights), made.Sum(s => s.Price), lost.Sum(s => s.Nights), lost.Sum(s => s.Price));
            })
            .OrderByDescending(row => row.Balance)
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
