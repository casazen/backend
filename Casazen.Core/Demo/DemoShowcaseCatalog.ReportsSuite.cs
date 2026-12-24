using Casazen.Core.Entities;

namespace Casazen.Core.Demo;

public static partial class DemoShowcaseCatalog
{
    /// <summary>Stays of 2026 and of 2025 seen on 17 December 2026: across New Year, without a price, cancelled, with a reported commission and without.</summary>
    public static IReadOnlyList<DemoReportStayTemplate> ReportStays { get; } =
    [
        new("TEST-REP-1", new(2026, 3, 1), 4, 400m, BookingSource.BookingCom, null, new(2026, 1, 10), null, Scenario.ReportsSuite),
        new("TEST-REP-2", new(2026, 6, 1), 3, 600m, BookingSource.Airbnb, 90m, new(2026, 2, 10), null, Scenario.ReportsSuite),
        new("TEST-REP-3", new(2026, 7, 1), 3, 0m, BookingSource.Agoda, null, new(2026, 5, 10), null, Scenario.ReportsSuite),
        new("TEST-REP-4", new(2026, 12, 30), 5, 500m, BookingSource.Direct, null, new(2026, 12, 12), null, Scenario.ReportsSuite),
        new("TEST-REP-5", new(2026, 9, 1), 2, 240m, BookingSource.Direct, null, new(2026, 5, 1), new(2026, 8, 20), Scenario.ReportsSuite),
        new("TEST-REP-6", new(2025, 8, 1), 8, 800m, BookingSource.Direct, null, new(2025, 3, 1), null, Scenario.ReportsSuite),
    ];
}

public sealed record DemoReportStayTemplate(
    string Key,
    DateOnly CheckIn,
    int Nights,
    decimal Price,
    BookingSource Source,
    decimal? ReportedCommission,
    DateOnly BookedOn,
    DateOnly? CancelledOn,
    string Scenario);
