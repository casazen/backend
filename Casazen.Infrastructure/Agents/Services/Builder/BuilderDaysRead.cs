using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>The days an answer says, in order, and the words that are not about them. A day without its year, or without its month, is the first one after the day before it.</summary>
internal sealed partial class BuilderDaysRead
{
    internal const string Months =
        "gennaio|gen|january|jan|febbraio|february|feb|marzo|march|mar|aprile|april|apr|maggio|mag|may|giugno|giu|june|jun|luglio|lug|july|jul|agosto|august|ago|aug|"
        + "settembre|september|sett|set|sept|sep|ottobre|october|ott|oct|novembre|november|nov|dicembre|december|dic|dec";

    // «Mar 10» is a Tuesday in Italian: before the day only a name that cannot be anything else is a month.
    internal const string MonthsBefore = "january|jan|february|feb|march|april|june|jun|july|jul|august|aug|september|sept|sep|october|oct|november|nov|december|dec";

    private const string Year = @"(?:,?\s+(?<y>\d{4}))?\b";

    private static readonly string[] MonthStarts = ["gen jan", "feb", "mar", "apr", "mag may", "giu jun", "lug jul", "ago aug", "set sep", "ott oct", "nov", "dic dec"];

    private static readonly string[] WeekDays = ["domenica sunday", "lunedi monday", "martedi tuesday", "mercoledi wednesday", "giovedi thursday", "venerdi friday", "sabato saturday"];

    private readonly List<DateOnly> _days = [];
    private readonly DateOnly _after;
    private readonly DateOnly _today;

    public BuilderDaysRead(string answer, DateOnly after, DateOnly today)
    {
        (_after, _today) = (after, today);
        var text = OneDay().Replace(TwoDays().Replace(First().Replace(Plain(answer), "1"), ReadTwo), ReadOne);
        HasDate = _days.Count > 0 || IsWrong;
        if (!HasDate)
            text = Number().Replace(text, ReadNumber);
        Left = [.. BuilderAnswerWords.Without(BuilderAnswerWords.Of(text), BuilderAnswerWords.Fillers, BuilderAnswerWords.AroundADay).Where(word => !IsTheDayOfOne(word))];
    }

    public IReadOnlyList<DateOnly> Days => _days;

    public IReadOnlyList<string> Left { get; }

    /// <summary>One of them is in no calendar.</summary>
    public bool IsWrong { get; private set; }

    /// <summary>It says a whole date, and not only a number.</summary>
    public bool HasDate { get; }

    /// <summary>Nothing says that the number is a day.</summary>
    public bool IsOnlyANumber { get; private set; }

    private DateOnly Before => _days.Count > 0 ? _days[^1] : _after;

    private string ReadTwo(Match match)
    {
        var (first, last, month) = (IntOf(match, "a"), IntOf(match, "b"), MonthOf(match.Groups["n"].Value));

        // «Dal 30 al 2 gennaio» starts the month before.
        var from = first < last ? month : month == 1 ? 12 : month - 1;
        var year = YearOf(match);
        Add(from, first, from > month ? year - 1 : year);
        Add(month, last, year);
        return " ";
    }

    private string ReadOne(Match match)
    {
        if (match.Groups["near"] is { Success: true, Value: var near })
            _days.Add(_today.AddDays(near switch { "oggi" or "today" => 0, "domani" or "tomorrow" => 1, _ => 2 }));
        else
            Add(match.Groups["n"].Success ? MonthOf(match.Groups["n"].Value) : IntOf(match, "m"), IntOf(match, "d"), YearOf(match));
        return " ";
    }

    private string ReadNumber(Match match)
    {
        var day = IntOf(match, "d");
        if (day is < 1 or > 31)
            return match.Value;

        IsOnlyANumber |= !match.Groups["said"].Success;
        var month = new DateOnly(Before.Year, Before.Month, 1);
        while (day > DateTime.DaysInMonth(month.Year, month.Month) || month.AddDays(day - 1) <= Before)
            month = month.AddMonths(1);
        _days.Add(month.AddDays(day - 1));
        return " ";
    }

    private void Add(int month, int day, int? year)
    {
        // Eight years are enough for the 29th of February.
        for (var candidate = year ?? Before.Year; candidate <= (year ?? Before.Year + 8); candidate++)
        {
            if (month is < 1 or > 12 || candidate is < 1 or > 9999 || day < 1 || day > DateTime.DaysInMonth(candidate, month))
                continue;

            var date = new DateOnly(candidate, month, day);
            if (year is null && date <= Before)
                continue;

            _days.Add(date);
            return;
        }

        IsWrong = true;
    }

    private bool IsTheDayOfOne(string word) => _days.Exists(day => WeekDays[(int)day.DayOfWeek].Split(' ').Contains(word));

    private static int IntOf(Match match, string group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

    private static int? YearOf(Match match) => match.Groups["y"].Success ? IntOf(match, "y") is var year && year < 100 ? 2000 + year : year : null;

    private static int MonthOf(string name) => Array.FindIndex(MonthStarts, starts => starts.Split(' ').Contains(name[..3])) + 1;

    private static string Plain(string text) =>
        string.Concat(text.Normalize(NormalizationForm.FormD).Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)).ToLowerInvariant();

    [GeneratedRegex(@"\bprimo\b", RegexOptions.CultureInvariant)]
    private static partial Regex First();

    [GeneratedRegex(
        @"\b(?<a>\d{1,2})\s*(?:[-–—/]|\bal\b|\bto\b)\s*(?<b>\d{1,2})\s+(?:di\s+)?(?<n>" + Months + @")\b\.?" + Year
        + @"|\b(?<n>" + MonthsBefore + @")\s+(?<a>\d{1,2})\s*(?:[-–—]|\bto\b)\s*(?<b>\d{1,2})\b" + Year,
        RegexOptions.CultureInvariant)]
    private static partial Regex TwoDays();

    [GeneratedRegex(
        @"\b(?<near>oggi|domani|dopodomani|today|tomorrow)\b"
        + @"|\b(?<y>\d{4})-(?<m>\d{1,2})-(?<d>\d{1,2})\b"
        + @"|\b(?<d>\d{1,2})[/.\-](?<m>\d{1,2})(?:[/.\-](?<y>\d{4}|\d{2}))?\b(?![/.\-]?\d)"
        + @"|\b(?<d>\d{1,2})(?:st|nd|rd|th|°|º)?\s+(?:di\s+|of\s+)?(?<n>" + Months + @")\b\.?" + Year
        + @"|\b(?<n>" + MonthsBefore + @")\s+(?<d>\d{1,2})(?:st|nd|rd|th)?\b" + Year,
        RegexOptions.CultureInvariant)]
    private static partial Regex OneDay();

    [GeneratedRegex(@"(?<said>\b(?:il|al|dal|giorno|the)\s+|\bl['’])?\b(?<d>\d{1,2})(?:(?<said>st|nd|rd|th|°|º)|\b)(?![.,:/]?\d)", RegexOptions.CultureInvariant)]
    private static partial Regex Number();
}
