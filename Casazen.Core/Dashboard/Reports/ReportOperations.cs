namespace Casazen.Core.Dashboard.Reports;

public sealed record ReportCleaningTurn(DateTime CompletedAt, DateTime? NextArrivalAt);

public sealed record ReportSupplierJob(
    Guid SupplierId,
    string SupplierName,
    DateTime RequestedAt,
    DateTime? AnsweredAt,
    bool AnsweredAutomatically,
    DateTime? CompletedAt,
    DateTime? DueAt,
    decimal? Amount,
    string? Currency,
    bool Disputed);

public enum ReportFilingKind
{
    Alloggiati,
    Istat,
    TouristTax,
}

public sealed record ReportFiling(ReportFilingKind Kind, string? Period, bool Applicable, DateTime? ProvenAt, DateTime? DeadlineAt);

public sealed record ReportFilingCount(int Done, int OnTime, int Total);

public sealed record ReportSupplierRow(
    Guid SupplierId,
    string SupplierName,
    int Jobs,
    decimal? OnTimeRate,
    int? MedianAnswerMinutes,
    decimal? AverageCost,
    int Disputes);

public sealed record ReportDoneAction(DateOnly Day, bool ByCasaZen);

public sealed record ReportDoneMonth(DateOnly Month, int ByCasaZen, int ByTeam);

public sealed record ReportOperationFigures(
    decimal? CleaningOnTimeRate,
    int CleaningCount,
    decimal? FilingsOnTimeRate,
    int FilingCount,
    int? MedianSupplierAnswerMinutes,
    int DisputeCount,
    int DoneByCasaZen,
    int DoneByTeam);

public sealed record ReportOperationsView(
    ReportOperationFigures Total,
    ReportOperationFigures? Previous,
    int OpenDisputes,
    IReadOnlyList<ReportSupplierRow> Suppliers,
    ReportFilingCount Alloggiati,
    ReportFilingCount IstatMonths,
    ReportFilingCount TouristTaxPeriods,
    IReadOnlyList<ReportDoneMonth> DoneByMonth,
    bool AmountsHidden);

public static class ReportOperationRules
{
    // A house nobody arrives in after the cleaning has no arrival to be late for: that cleaning says nothing about punctuality.
    public static decimal? CleaningOnTimeRate(IReadOnlyCollection<ReportCleaningTurn> turns)
    {
        ArgumentNullException.ThrowIfNull(turns);

        var timed = turns.Where(t => t.NextArrivalAt is not null).ToList();
        return ReportMath.Ratio(timed.Count(t => t.CompletedAt <= t.NextArrivalAt), timed.Count);
    }

    public static IReadOnlyList<ReportSupplierRow> SuppliersOf(IEnumerable<ReportSupplierJob> jobs, string currency, bool amountsHidden)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        return jobs
            .GroupBy(j => j.SupplierId)
            .Select(g =>
            {
                var completed = g.Where(j => j.CompletedAt is not null).ToList();
                var due = completed.Where(j => j.DueAt is not null).ToList();
                var priced = completed.Where(j => j.Amount is not null && ReportMath.SameCurrency(j.Currency, currency)).ToList();
                return new ReportSupplierRow(
                    g.Key,
                    g.OrderByDescending(j => j.RequestedAt).First().SupplierName,
                    completed.Count,
                    ReportMath.Ratio(due.Count(j => j.CompletedAt <= j.DueAt), due.Count),
                    MedianAnswerMinutes(g.ToList()),
                    amountsHidden ? null : ReportMath.Average(priced.Sum(j => j.Amount!.Value), priced.Count),
                    g.Count(j => j.Disputed));
            })
            .OrderByDescending(r => r.Jobs)
            .ThenBy(r => r.SupplierName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.SupplierId)
            .ToList();
    }

    public static int? MedianAnswerMinutes(IReadOnlyCollection<ReportSupplierJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        var minutes = jobs
            .Where(j => j.AnsweredAt is not null && !j.AnsweredAutomatically)
            .Select(j => Math.Max(0, (j.AnsweredAt!.Value - j.RequestedAt).TotalMinutes));
        return ReportMath.Median(minutes) is { } median ? (int)Math.Round(median, MidpointRounding.AwayFromZero) : null;
    }

    public static ReportFilingCount StaysOf(IReadOnlyCollection<ReportFiling> filings, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(filings);

        var due = DueOf(filings, ReportFilingKind.Alloggiati, nowUtc);
        return new ReportFilingCount(due.Count(f => f.ProvenAt is not null), due.Count(IsOnTime), due.Count);
    }

    // A month is sent when every house that owes it has its proof: one missing house leaves the month open.
    public static ReportFilingCount PeriodsOf(IReadOnlyCollection<ReportFiling> filings, ReportFilingKind kind, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(filings);

        var periods = DueOf(filings, kind, nowUtc).GroupBy(f => f.Period ?? string.Empty, StringComparer.Ordinal).ToList();
        return new ReportFilingCount(
            periods.Count(p => p.All(f => f.ProvenAt is not null)), periods.Count(p => p.All(IsOnTime)), periods.Count);
    }

    public static IReadOnlyList<ReportDoneMonth> ByMonth(IReadOnlyCollection<ReportDoneAction> actions, ReportPeriod period)
    {
        ArgumentNullException.ThrowIfNull(actions);

        var byMonth = actions.ToLookup(a => new DateOnly(a.Day.Year, a.Day.Month, 1));
        return ReportMath.MonthsOf(period)
            .Select(month => new ReportDoneMonth(month, byMonth[month].Count(a => a.ByCasaZen), byMonth[month].Count(a => !a.ByCasaZen)))
            .ToList();
    }

    private static List<ReportFiling> DueOf(IEnumerable<ReportFiling> filings, ReportFilingKind kind, DateTime nowUtc) =>
        filings.Where(f => f.Kind == kind && f.Applicable && (f.ProvenAt is not null || f.DeadlineAt is null || f.DeadlineAt <= nowUtc)).ToList();

    private static bool IsOnTime(ReportFiling filing) =>
        filing.ProvenAt is { } proven && (filing.DeadlineAt is not { } deadline || proven <= deadline);
}
