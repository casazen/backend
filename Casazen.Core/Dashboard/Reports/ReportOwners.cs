using Casazen.Core.Entities.Enums;
using Casazen.Core.Owners.Services;

namespace Casazen.Core.Dashboard.Reports;

public sealed record ReportStayNights(DateOnly CheckIn, DateOnly CheckOut);

public sealed record ReportOwnerLedgerLine(
    Guid OwnerId,
    Guid PropertyId,
    DateOnly Day,
    OwnerLedgerEntryType Type,
    OwnerLedgerSourceType Source,
    decimal Amount,
    string Currency,
    bool Forecast,
    Guid? BookingId = null);

public sealed record ReportOwnerLedger(IReadOnlyList<ReportOwnerLedgerLine> Lines, ReportMarginMonths? Months);

public sealed record ReportOwnerUse(Guid PropertyId, int Nights);

public sealed record ReportOwnerFigures(decimal Revenue, decimal Due, decimal? DueShare, int OwnerCount, int PropertyCount, int OwnNights, decimal? OwnNightsValue);

public sealed record ReportOwnerRow(
    Guid OwnerId, string? OwnerName, bool Anonymized, int PropertyCount, decimal Revenue, decimal Due, decimal DuePerMonth, decimal? PreviousDue);

public sealed record ReportOwnerStatements(int Sent, int Expected);

public sealed record ReportExpiringMandate(Guid MandateId, Guid OwnerId, string? OwnerName, DateOnly ValidTo);

public sealed record ReportOwnersView(
    ReportOwnerFigures Total,
    ReportOwnerFigures? Previous,
    decimal ToTransfer,
    int ToTransferCount,
    ReportOwnerStatements Statements,
    ReportMarginMonths? Months,
    IReadOnlyList<ReportExpiringMandate> Expiring,
    IReadOnlyList<ReportOwnerRow> Rows);

public static class ReportOwnerRules
{
    public const int ExpiringWithinDays = 90;

    // The owner's due is the net of the monthly statement before the withholding; what the agency bears and the transfers are not part of it.
    public static bool IsDue(OwnerLedgerEntryType type) =>
        OwnerBookingNetRules.KindOf(type) is not null || type == OwnerLedgerEntryType.Correction;

    public static bool IsCleaningRecharge(ReportOwnerLedgerLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return line.Type == OwnerLedgerEntryType.OwnerCharge
               && line.Source is OwnerLedgerSourceType.CleaningRequest or OwnerLedgerSourceType.MandateFlatFee;
    }

    // The statements count a stay on its departure, Report counts every night in its own month: a line of a stay follows its nights, any other its day.
    public static IReadOnlyList<ReportOwnerLedgerLine> Apportion(
        IEnumerable<ReportOwnerLedgerLine> lines, IReadOnlyDictionary<Guid, ReportStayNights> stays, ReportPeriod period)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(stays);
        ArgumentNullException.ThrowIfNull(period);

        var counted = new List<ReportOwnerLedgerLine>();
        foreach (var line in lines)
        {
            if (line.BookingId is not { } bookingId)
            {
                if (period.Contains(line.Day))
                    counted.Add(line);
                continue;
            }

            if (!stays.TryGetValue(bookingId, out var stay))
                continue;

            var nights = stay.CheckOut.DayNumber - stay.CheckIn.DayNumber;
            var inside = NightsWithin(stay.CheckIn, stay.CheckOut, period);
            if (inside > 0)
                counted.Add(inside == nights ? line : line with { Amount = line.Amount * inside / nights });
        }

        return counted;
    }

    public static IReadOnlyList<ReportMarginOwnerShare> SharesOf(IEnumerable<ReportOwnerLedgerLine> lines, string currency)
    {
        ArgumentNullException.ThrowIfNull(lines);

        return lines
            .Where(l => ReportMath.SameCurrency(l.Currency, currency))
            .GroupBy(l => l.PropertyId)
            .Select(g => new ReportMarginOwnerShare(
                g.Key, g.Where(l => IsDue(l.Type)).Sum(l => l.Amount), -g.Where(IsCleaningRecharge).Sum(l => l.Amount)))
            .ToList();
    }

    public static ReportOwnerFigures FiguresOf(
        IReadOnlyCollection<ReportOwnerLedgerLine> lines, string currency, IReadOnlyCollection<ReportOwnerUse> own,
        IReadOnlyDictionary<Guid, decimal?> nightlyRates)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(own);
        ArgumentNullException.ThrowIfNull(nightlyRates);

        var mine = lines.Where(l => ReportMath.SameCurrency(l.Currency, currency)).ToList();
        var revenue = ReportMath.Money(RevenueOf(mine));
        var due = ReportMath.Money(DueOf(mine));
        var priced = own.Where(o => nightlyRates.GetValueOrDefault(o.PropertyId) is not null).ToList();
        return new ReportOwnerFigures(
            revenue,
            due,
            ReportMath.Ratio(due, revenue),
            mine.Select(l => l.OwnerId).Distinct().Count(),
            mine.Select(l => l.PropertyId).Distinct().Count(),
            own.Sum(o => o.Nights),
            priced.Count == 0 ? null : ReportMath.Money(priced.Sum(o => o.Nights * nightlyRates[o.PropertyId]!.Value)));
    }

    public static IReadOnlyList<ReportOwnerRow> RowsOf(
        IReadOnlyCollection<ReportOwnerLedgerLine> lines,
        IReadOnlyCollection<ReportOwnerLedgerLine>? previous,
        string currency,
        ReportPeriod period,
        IReadOnlyDictionary<Guid, (string? Name, bool Anonymized)> owners)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(owners);

        var months = ReportMath.MonthsOf(period).Count;
        var before = previous?
            .Where(l => ReportMath.SameCurrency(l.Currency, currency))
            .GroupBy(l => l.OwnerId)
            .ToDictionary(g => g.Key, g => ReportMath.Money(DueOf(g)));
        return lines
            .Where(l => ReportMath.SameCurrency(l.Currency, currency) && owners.ContainsKey(l.OwnerId))
            .GroupBy(l => l.OwnerId)
            .Select(g =>
            {
                var (name, anonymized) = owners[g.Key];
                var due = ReportMath.Money(DueOf(g));
                return new ReportOwnerRow(
                    g.Key, name, anonymized, g.Select(l => l.PropertyId).Distinct().Count(), ReportMath.Money(RevenueOf(g)), due,
                    ReportMath.Money(due / months), before?.TryGetValue(g.Key, out var old) == true ? old : null);
            })
            .OrderByDescending(r => r.Due)
            .ThenBy(r => r.OwnerName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.OwnerId)
            .ToList();
    }

    public static int NightsWithin(DateOnly start, DateOnly end, ReportPeriod period) =>
        OwnerBookingNetRules.NightsWithin(start, end, period.From, period.To);

    private static decimal RevenueOf(IEnumerable<ReportOwnerLedgerLine> lines) =>
        lines.Where(l => l.Type == OwnerLedgerEntryType.BookingRevenue).Sum(l => l.Amount);

    private static decimal DueOf(IEnumerable<ReportOwnerLedgerLine> lines) => lines.Where(l => IsDue(l.Type)).Sum(l => l.Amount);
}
