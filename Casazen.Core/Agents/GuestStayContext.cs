using System.Globalization;

namespace Casazen.Core.Agents;

/// <summary>
/// The few things of a stay that the counts of the guest requests are divided by: the arrival, the kind of group, the language, the season. Codes only, too coarse to say who
/// the guest is.
/// </summary>
public sealed record GuestStayContext(string Arrival, string Group, string? Language, string Season)
{
    public const string Anyone = "all";
    public const string AfterNine = "arrival.after21";

    private const string Daytime = "arrival.before21";
    private const string UnknownArrival = "arrival.unknown";
    private const string Late = "late";
    private const int LateHour = 21;

    // The languages of the check-in: any other one counts together, or a rare language would point to one family.
    private static readonly HashSet<string> Languages = new(["it", "en", "de", "fr", "es"], StringComparer.Ordinal);

    public static GuestStayContext Of(string? expectedArrival, int adults, int children, string? language, DateTime checkIn) => new(
        ArrivalOf(expectedArrival),
        children > 0 ? "group.family" : adults switch { <= 1 => "group.single", 2 => "group.couple", _ => "group.friends" },
        language is { Length: >= 2 } ? $"language.{(Languages.Contains(language[..2].ToLowerInvariant()) ? language[..2].ToLowerInvariant() : "other")}" : null,
        checkIn.Month switch { 12 or 1 or 2 => "season.winter", 3 or 4 or 5 => "season.spring", 6 or 7 or 8 => "season.summer", _ => "season.autumn" });

    public IEnumerable<string> Codes => new[] { Anyone, Arrival, Group, Language, Season }.OfType<string>().Where(code => code != UnknownArrival);

    public bool Matches(string code) => Codes.Contains(code, StringComparer.Ordinal);

    public static bool IsLate(string? expectedArrival) => ArrivalOf(expectedArrival) == AfterNine;

    private static string ArrivalOf(string? expected)
    {
        if (string.Equals(expected, Late, StringComparison.OrdinalIgnoreCase))
            return AfterNine;
        return TimeOnly.TryParseExact(expected, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.Hour is >= LateHour or < 5 ? AfterNine : Daytime
            : UnknownArrival;
    }
}
