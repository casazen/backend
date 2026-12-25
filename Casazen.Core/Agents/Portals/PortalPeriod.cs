using System.Globalization;
using System.Text.RegularExpressions;

namespace Casazen.Core.Agents.Portals;

/// <summary>What a filing is about: a month («2026-11»), a quarter («2026-Q4») or a year («2026»).</summary>
public sealed partial record PortalPeriod(PortalPeriodKind Kind, int Year, int Number)
{
    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it-IT");

    public static PortalPeriod? Parse(PortalPeriodKind kind, string? text)
    {
        if (text is null || Text().Match(text) is not { Success: true } match)
            return null;

        var year = int.Parse(match.Groups["year"].ValueSpan, CultureInfo.InvariantCulture);
        return kind switch
        {
            PortalPeriodKind.Year when !match.Groups["month"].Success && !match.Groups["quarter"].Success => new PortalPeriod(kind, year, 1),
            PortalPeriodKind.Quarter when match.Groups["quarter"] is { Success: true } quarter => new PortalPeriod(kind, year, quarter.ValueSpan[0] - '0'),
            PortalPeriodKind.Month when match.Groups["month"] is { Success: true } month && int.Parse(month.ValueSpan, CultureInfo.InvariantCulture) is >= 1 and <= 12 and var number
                => new PortalPeriod(kind, year, number),
            _ => null,
        };
    }

    /// <summary>The last period that is over.</summary>
    public static PortalPeriod Last(PortalPeriodKind kind, DateOnly today) => Of(kind, today).Previous();

    public static PortalPeriod Of(PortalPeriodKind kind, DateOnly day) => kind switch
    {
        PortalPeriodKind.Month => new PortalPeriod(kind, day.Year, day.Month),
        PortalPeriodKind.Quarter => new PortalPeriod(kind, day.Year, ((day.Month - 1) / 3) + 1),
        PortalPeriodKind.Year => new PortalPeriod(kind, day.Year, 1),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "No period"),
    };

    public DateOnly Start => new(Year, Kind switch { PortalPeriodKind.Month => Number, PortalPeriodKind.Quarter => ((Number - 1) * 3) + 1, _ => 1 }, 1);

    public PortalPeriod Previous() => Of(Kind, Start.AddDays(-1));

    public PortalPeriod Next() => Of(Kind, Start.AddMonths(Kind switch { PortalPeriodKind.Month => 1, PortalPeriodKind.Quarter => 3, _ => 12 }));

    /// <summary>The day a filing about this period is due: in the month that follows it.</summary>
    public DateOnly Due(int day)
    {
        var after = Next().Start;
        return new DateOnly(after.Year, after.Month, day);
    }

    public IReadOnlyDictionary<string, string> Values()
    {
        var month = Start.Month;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["period"] = ToString(),
            ["period.year"] = Year.ToString(CultureInfo.InvariantCulture),
            ["period.month"] = month.ToString("00", CultureInfo.InvariantCulture),
            ["period.monthName"] = Italian.DateTimeFormat.GetMonthName(month),
            ["period.quarter"] = (((month - 1) / 3) + 1).ToString(CultureInfo.InvariantCulture),
        };
    }

    public override string ToString() => Kind switch
    {
        PortalPeriodKind.Month => string.Create(CultureInfo.InvariantCulture, $"{Year:0000}-{Number:00}"),
        PortalPeriodKind.Quarter => string.Create(CultureInfo.InvariantCulture, $"{Year:0000}-Q{Number}"),
        _ => Year.ToString("0000", CultureInfo.InvariantCulture),
    };

    [GeneratedRegex(@"^(?<year>20\d{2})(?:-(?:(?<month>\d{2})|Q(?<quarter>[1-4])))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Text();
}
