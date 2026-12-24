using Casazen.Core.Dashboard.Reports;
using Xunit;

namespace Casazen.Tests.Unit.Dashboard.Reports;

public class ReportOperationRulesTests
{
    private static readonly DateTime Noon = new(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void CleaningOnTimeRate_NoArrivalAfter_IsNotCounted() =>
        Assert.Equal(0.5m, ReportOperationRules.CleaningOnTimeRate(
            [new(Noon, Noon.AddHours(1)), new(Noon, Noon.AddMinutes(-1)), new(Noon, null)]));

    [Fact]
    public void SuppliersOf_JobsOfOneSupplier_CountsPunctualityAnswersAndCost()
    {
        var supplier = Guid.NewGuid();
        ReportSupplierJob Job(int answer, int late, decimal? amount, string currency = "EUR", bool auto = false, bool disputed = false) => new(
            supplier, "Pulizie TEST", Noon, Noon.AddMinutes(answer), auto, Noon.AddDays(1).AddMinutes(late), Noon.AddDays(1), amount, currency, disputed);

        var row = Assert.Single(ReportOperationRules.SuppliersOf(
            [Job(10, 0, 60m), Job(30, -5, 80m, disputed: true), Job(0, 20, 500m, "CHF", auto: true), Job(50, 1, null)], "EUR", false));

        Assert.Equal(new ReportSupplierRow(supplier, "Pulizie TEST", 4, 0.5m, 30, 70m, 1), row);
    }

    [Fact]
    public void SuppliersOf_AmountsHidden_LeavesTheCostOut()
    {
        var job = new ReportSupplierJob(Guid.NewGuid(), "Pulizie TEST", Noon, null, false, Noon, null, 60m, "EUR", false);

        Assert.Null(Assert.Single(ReportOperationRules.SuppliersOf([job], "EUR", true)).AverageCost);
    }

    [Fact]
    public void StaysOf_NotDueYet_IsNeitherLateNorOnTime()
    {
        ReportFiling[] filings =
        [
            new(ReportFilingKind.Alloggiati, null, true, Noon.AddHours(-2), Noon),
            new(ReportFilingKind.Alloggiati, null, true, Noon.AddHours(2), Noon),
            new(ReportFilingKind.Alloggiati, null, true, null, Noon),
            new(ReportFilingKind.Alloggiati, null, true, null, Noon.AddDays(3)),
            new(ReportFilingKind.Alloggiati, null, false, null, Noon),
        ];

        Assert.Equal(new ReportFilingCount(2, 1, 3), ReportOperationRules.StaysOf(filings, Noon.AddDays(1)));
    }

    [Fact]
    public void PeriodsOf_OneHouseMissing_LeavesTheMonthOpen()
    {
        ReportFiling[] filings =
        [
            new(ReportFilingKind.Istat, "2026-04", true, Noon, Noon.AddDays(1)),
            new(ReportFilingKind.Istat, "2026-04", true, null, Noon),
            new(ReportFilingKind.Istat, "2026-03", true, Noon, null),
        ];

        Assert.Equal(new ReportFilingCount(1, 1, 2), ReportOperationRules.PeriodsOf(filings, ReportFilingKind.Istat, Noon.AddDays(1)));
    }

    [Fact]
    public void ByMonth_ActionsOfTwoMonths_KeepsTheEmptyMonth()
    {
        var months = ReportOperationRules.ByMonth(
            [new(new DateOnly(2026, 1, 5), true), new(new DateOnly(2026, 1, 9), false), new(new DateOnly(2026, 3, 1), true)],
            new ReportPeriod(new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 31)));

        Assert.Equal([(1, 1), (0, 0), (1, 0)], months.Select(m => (m.ByCasaZen, m.ByTeam)));
    }
}
