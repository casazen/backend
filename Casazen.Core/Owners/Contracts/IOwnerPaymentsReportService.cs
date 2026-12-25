using System.Globalization;
using Casazen.Core.Exceptions;

namespace Casazen.Core.Owners.Contracts;

public enum OwnerReportPart
{
    /// <summary>The payments to the owner, by the day they are made.</summary>
    Payments,

    /// <summary>One line for each month: stays, commissions, costs, what is left to the owner.</summary>
    Months,

    Stays,

    Costs,
}

public enum OwnerReportFormat
{
    Xlsx,
    Csv,
    Pdf,
}

/// <param name="OwnerId"><c>null</c> for the payments of every owner.</param>
/// <param name="From">The first day of the first month.</param>
/// <param name="To">The first day of the last month, included.</param>
public sealed record OwnerPaymentsReportRequest(Guid? OwnerId, DateOnly From, DateOnly To, IReadOnlyList<OwnerReportPart> Parts, OwnerReportFormat Format)
{
    public const string Address = "/api/agents/reports/owner-payments";

    public const int MaxMonths = 12;

    public const string MonthFormat = "yyyy-MM";

    public const string InvalidCode = "owners.report_invalid";

    public DateOnly LastDay => To.AddMonths(1).AddDays(-1);

    public IEnumerable<DateOnly> Months()
    {
        for (var month = From; month <= To; month = month.AddMonths(1))
            yield return month;
    }

    /// <summary>Only what the page of the file may ask: one year at most, and what belongs to one owner only for one owner.</summary>
    public static OwnerPaymentsReportRequest Of(Guid? ownerId, string? from, string? to, IReadOnlyCollection<string>? parts, string? format)
    {
        if (!TryMonth(from, out var first) || !TryMonth(to ?? from, out var last) || last < first || ((last.Year - first.Year) * 12) + last.Month - first.Month >= MaxMonths)
            throw Invalid();

        var asked = new List<OwnerReportPart>();
        foreach (var name in parts is { Count: > 0 } ? parts : [nameof(OwnerReportPart.Payments)])
        {
            if (!Enum.TryParse<OwnerReportPart>(name, ignoreCase: true, out var part) || !Enum.IsDefined(part))
                throw Invalid();
            asked.Add(part);
        }

        if (!Enum.TryParse<OwnerReportFormat>(format ?? nameof(OwnerReportFormat.Xlsx), ignoreCase: true, out var kind) || !Enum.IsDefined(kind)
            || (ownerId is null && asked.Exists(part => part != OwnerReportPart.Payments)))
        {
            throw Invalid();
        }

        return new OwnerPaymentsReportRequest(ownerId, first, last, [.. asked.Distinct().Order()], kind);
    }

    public string ToAddress()
    {
        var owner = OwnerId is { } id ? $"&owner={id:D}" : string.Empty;
        var parts = string.Join(',', Parts.Select(part => part.ToString().ToLowerInvariant()));
        return string.Create(CultureInfo.InvariantCulture, $"{Address}?from={Month(From)}&to={Month(To)}{owner}&parts={parts}&format={Format.ToString().ToLowerInvariant()}");
    }

    public static string Month(DateOnly month) => month.ToString(MonthFormat, CultureInfo.InvariantCulture);

    public static bool TryMonth(string? text, out DateOnly month) =>
        DateOnly.TryParseExact(text, MonthFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out month) && month.Year is >= 2000 and <= 2100;

    private static DomainRuleException Invalid() => new(InvalidCode, "OwnerPeriodInvalid");
}

public sealed record OwnerReportFile(byte[] Content, string ContentType, string FileName);

/// <summary>A report with only the parts somebody asked for. Built when it is opened from the same amounts of the statements, never stored: a copy would grow old.</summary>
public interface IOwnerPaymentsReportService
{
    Task<OwnerReportFile> BuildAsync(Guid orgId, OwnerPaymentsReportRequest request, string? language, CancellationToken ct);
}
