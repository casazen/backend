using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Pricing;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>«Dal 10 al 13 marzo», written in December, is the March that comes: a model often writes the year that is ending.</summary>
internal static partial class BuilderDays
{
    private const string Arrival = "checkIn";
    private const string Departure = "checkOut";
    private const string First = "from";
    private const string Last = "to";
    private const int AYearAhead = 12;

    private static readonly string[][] MonthsByStart =
        [["gen", "jan"], ["feb"], ["mar"], ["apr"], ["mag", "may"], ["giu", "jun"], ["lug", "jul"], ["ago", "aug"], ["set", "sep"], ["ott", "oct"], ["nov"], ["dic", "dec"]];

    /// <param name="said">The words of the person: with a year in them the days are exactly the ones they wrote.</param>
    public static JsonElement Ahead(JsonElement input, string said, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(said);
        if (DayOf(input, Arrival) is not { } arrival || arrival >= today || arrival.AddYears(1) < today || AYear().IsMatch(said) || !IsWritten(arrival, said))
            return input;

        var months = MonthsAhead(arrival, said, today);
        if (Later(arrival, months) is not { } next)
            return input;

        var moved = new Dictionary<string, string>(StringComparer.Ordinal) { [Arrival] = Written(next) };
        if (DayOf(input, Departure) is { } departure && departure < next)
        {
            if (Later(departure, months) is not { } leaves)
                return input;
            moved[Departure] = Written(leaves);
        }

        return AgentToolInput.With(input, moved);
    }

    /// <summary>
    /// «Alza del 20% le notti dal 30 dicembre al 2 gennaio», written on the 10th of January, are the ones of the end of this year. Only a period that is all behind is moved, and only
    /// when its first day or its month is in their words: «la settimana scorsa» stays where it is, and is refused as it has to be.
    /// </summary>
    public static JsonElement PeriodAhead(JsonElement input, string said, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(said);
        if (DayOf(input, First) is not { } first || DayOf(input, Last) is not { } last || last < first || last >= today || last.AddYears(1) < today || AYear().IsMatch(said)
            || !(IsWritten(first, said) || IsNamed(first.Month, said)))
        {
            return input;
        }

        var months = MonthsAhead(first, said, today);
        return Later(first, months) is { } from && Later(last, months) is { } to
            ? AgentToolInput.With(input, new Dictionary<string, string>(StringComparer.Ordinal) { [First] = Written(from), [Last] = Written(to) })
            : input;
    }

    /// <summary>The next Easter, only when they speak of it: its day changes every year, and a model makes it up.</summary>
    public static string? EasterIn(string said, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(said);
        if (!Easter().IsMatch(said))
            return null;

        var next = ItalianPublicHolidays.EasterSunday(today.Year);
        return Written(next >= today ? next : ItalianPublicHolidays.EasterSunday(today.Year + 1));
    }

    /// <summary>«Marzo 2027 è già passato: intendi marzo 2028?», asked in December 2026: a model that counts wrong, and never something to ask.</summary>
    public static bool IsWronglyPast(string question, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (!AlreadyPast().IsMatch(question) || AMonth().Match(question) is not { Success: true } month)
            return false;

        // A month without a year is the next one that comes, unless it is the one of now.
        if (!month.Groups["year"].Success)
            return !MonthsByStart[today.Month - 1].Any(start => month.Groups["month"].Value.StartsWith(start, StringComparison.OrdinalIgnoreCase));

        var number = Array.FindIndex(MonthsByStart, starts => starts.Any(start => month.Groups["month"].Value.StartsWith(start, StringComparison.OrdinalIgnoreCase))) + 1;
        return new DateOnly(int.Parse(month.Groups["year"].Value, CultureInfo.InvariantCulture), number, 1).AddMonths(1) > today;
    }

    // «Ieri» is a day too, and the same one of next year is not what they mean. Neither is the 20 of «alza del 20%».
    private static bool IsWritten(DateOnly day, string said) => BuilderSpareQuestions.WritesAlone(day.Day, said);

    // «Dal 20 al 22», written on the 27th with no month, are the days of the month that comes. With their month, or in a month the model chose, they are the ones of next year.
    private static int MonthsAhead(DateOnly first, string said, DateOnly today) =>
        (first.Year, first.Month) == (today.Year, today.Month) && !AMonth().IsMatch(said) && !AShortMonth().IsMatch(said) ? 1 : AYearAhead;

    /// <returns>Nothing when the month that comes has no such day: the 31st is not the 30th.</returns>
    private static DateOnly? Later(DateOnly day, int months) => day.AddMonths(months) is var later && (months == AYearAhead || later.Day == day.Day) ? later : null;

    private static bool IsNamed(int month, string said) =>
        AMonth().Matches(said).Any(found => MonthsByStart[month - 1].Any(start => found.Groups["month"].Value.StartsWith(start, StringComparison.OrdinalIgnoreCase)));

    private static DateOnly? DayOf(JsonElement input, string member) =>
        input.ValueKind == JsonValueKind.Object && input.TryGetProperty(member, out var value) && value.ValueKind == JsonValueKind.String
        && DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : null;

    private static string Written(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\b20\d\d\b|\b\d{1,2}[/.]\d{1,2}[/.]\d\d\b", RegexOptions.CultureInvariant)]
    private static partial Regex AYear();

    [GeneratedRegex(@"\b(?:già|gia) passat\w+|\b(?:already|in the) past\b|\balready (?:over|gone|passed)\b|\bhas passed\b|\bnel passato\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AlreadyPast();

    [GeneratedRegex(@"\b(?<month>gennaio|febbraio|marzo|aprile|maggio|giugno|luglio|agosto|settembre|ottobre|novembre|dicembre|january|february|march|april|may|june|july|august|september|october|november|december)(?: (?<year>20\d\d))?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AMonth();

    [GeneratedRegex(@"\b(?:pasqu\w+|easter)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Easter();

    // «10 mar», «dic. 20», «10/3»: a month they did not write in full.
    [GeneratedRegex(
        @"\b\d{1,2}°?\s+(?:gen|feb|mar|apr|mag|giu|lug|ago|sett?|ott|nov|dic|jan|jun|jul|aug|sept?|oct|dec)\b|\b(?:gen|feb|mar|apr|mag|giu|lug|ago|sett?|ott|nov|dic|jan|jun|jul|aug|sept?|oct|dec)\.?\s+\d{1,2}\b|\b\d{1,2}[/.]\d{1,2}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AShortMonth();
}
