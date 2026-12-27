using System.Collections.Frozen;
using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Knowledge;
using Casazen.Core.Search;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// The questions the person is spared. Whatever changes something is shown before the yes, so how the request was read is seen there: asking it first costs an answer and a call
/// for what one look corrects.
/// </summary>
internal static partial class BuilderSpareQuestions
{
    private const int LastDayOfAMonth = 31;

    private const int LongestUnit = 24;

    private const string Percent = "%";

    private const string Money = "money";

    private static readonly FrozenSet<string> UpTo = new[] { "al", "all", "a", "to", "until", "till", "through", "fino al", "fino a" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> AroundADay = new[] { "st", "nd", "rd", "th", "il", "l", "the" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> Joins = new[] { "e", "ed", "o", "od", "and", "or" }.ToFrozenSet(StringComparer.Ordinal);

    // What a number counts, when the word after it says so: «2 ospiti» are not the 2nd of the month and «10%» is not the 10th.
    private static readonly FrozenDictionary<string, string> Units = new (string Role, IEnumerable<string> Words)[]
        {
            (Money, BuilderAnswerWords.Currencies.Keys), (Percent, ["percent", "percento"]), ("adults", BuilderAnswerWords.Adults), ("children", BuilderAnswerWords.Children),
            ("people", BuilderAnswerWords.People), ("years", BuilderAnswerWords.Years), ("nights", BuilderAnswerWords.Nights), ("weeks", BuilderAnswerWords.Weeks),
            ("days", ["giorno", "giorni", "day", "days"]), ("hours", ["ora", "ore", "hour", "hours"]), ("minutes", ["minuto", "minuti", "minute", "minutes", "min"]),
            ("months", ["mese", "mesi", "month", "months"]), ("beds", ["letto", "letti", "bed", "beds"]), ("rooms", ["camera", "camere", "stanza", "stanze", "room", "rooms"]),
            ("times", ["volta", "volte", "time", "times"]),
        }
        .SelectMany(unit => unit.Words.Select(word => (Word: word, unit.Role))).DistinctBy(unit => unit.Word)
        .ToFrozenDictionary(unit => unit.Word, unit => unit.Role, StringComparer.Ordinal);

    private static readonly FrozenSet<string> BeforeAnAmount = new[]
        {
            "a", "ad", "di", "e", "i", "gli", "massimo", "max", "minimo", "almeno", "limite", "tetto", "soglia", "importo", "sotto", "sopra", "oltre",
            "to", "of", "is", "under", "over", "above", "below", "limit", "cap", "threshold", "amount", "maximum", "minimum", "least", "most",
        }.ToFrozenSet(StringComparer.Ordinal);

    // After an amount the sentence goes on: any other word would be what the number counts, «i 3 fornitori».
    private static readonly FrozenSet<string> AfterAnAmount = new[]
        {
            "il", "lo", "la", "i", "gli", "le", "l", "un", "una", "per", "a", "al", "alla", "ai", "e", "ed", "o", "se", "quando", "come", "di", "del", "della", "in", "su",
            "the", "an", "for", "to", "and", "or", "if", "when", "as", "on", "at",
        }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> OfTheCalendar = ProductWords.Of(
            "notte notti night nights giorno giorni day days checkout check partenza departure arrivo arrival incluso inclusa compreso compresa included escluso esclusa excluded fino until ultima ultimo last "
            + "prima primo first quindi only")
        .ToFrozenSet(StringComparer.Ordinal);

    // The words a question about days is asked with: «quali notti?», «fino a che giorno?», «which dates?».
    private static readonly FrozenSet<string> AsksOfDays = new[]
        {
            "notte", "notti", "giorno", "giorni", "data", "date", "periodo", "checkout", "check", "partenza", "arrivo", "quando",
            "night", "nights", "day", "days", "dates", "period", "departure", "arrival", "when",
            "gennaio", "febbraio", "marzo", "aprile", "maggio", "giugno", "luglio", "agosto", "settembre", "ottobre", "novembre", "dicembre",
            "january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december",
        }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> UnitsOfTheCalendar = new[] { "nights", "days", "weeks", "months" }.ToFrozenSet(StringComparer.Ordinal);

    // What is remembered is written at once: nothing shows it before a yes.
    public static bool IsOne(SaidQuestion asked, Understanding said, string wrote) =>
        (said.Intent != Understanding.Unclear || said.Functions.Count > 0) && said.Intent != Understanding.Remember
        && (IsYesOrNo(asked) || (SaysWhatItCounts(asked) && (IsAmongTheirWords(asked, wrote) || IsAboutTheirDays(asked, wrote))));

    /// <summary>
    /// «Il 20», and not «il 20%» or «20 euro»: the number is in their words, and the word after it does not say it counts something else. A number too long to be read, a
    /// telephone, is not it and hides no other.
    /// </summary>
    public static bool WritesAlone(int number, string wrote)
    {
        foreach (Match digits in Digits().Matches(wrote))
        {
            if (int.TryParse(digits.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value == number && RoleOf(wrote, digits) is null)
                return true;
        }

        return false;
    }

    /// <summary>«Alza a 90 il limite»: the only number they wrote, after a word that brings an amount and before nothing it could count, is the amount.</summary>
    public static bool SaysTheAmount(string wrote)
    {
        if (NumbersOf(wrote) is not [{ Value: > 0, Role: null or Money } only] || only.Start == 0 || wrote[only.Start] == '0' || wrote[only.Start - 1] != ' ')
            return false;
        if (only.Role == Money)
            return true;

        var after = wrote.AsSpan(only.End).TrimStart(' ');
        var goesOn = after.Length == 0 || after[0] is ',' or '.' or ';' or '!' or '?' or ')'
            || (char.IsLetter(after[0]) && BuilderAnswerWords.Of(after[..Math.Min(after.Length, LongestUnit)].ToString()) is [var next, ..] && AfterAnAmount.Contains(next));
        return goesOn && BuilderAnswerWords.Of(wrote[..only.Start]) is [.., var before] && BeforeAnAmount.Contains(before);
    }

    // «3», «4», «5» say nothing of what they count: they are the days of who wrote «dal 3 al 6» after «quali notti?», and the guests nobody told after «quanti ospiti?».
    private static bool SaysWhatItCounts(SaidQuestion asked) =>
        asked.Options is not { } options
        || !options.Any(option => WordsOf(option.Label).Count == 0 && NumbersOf(option.Label) is { Count: > 0 } numbers && numbers.TrueForAll(number => number.Role is null))
        || (BuilderAnswerWords.Of(asked.Text) is var words && words.Any(AsksOfDays.Contains)
            && !words.Any(word => Units.TryGetValue(word, out var role) && !UnitsOfTheCalendar.Contains(role)));

    // «Vuoi i prezzi per tutto marzo?», sì or no: the yes is how the request was read.
    private static bool IsYesOrNo(SaidQuestion asked) =>
        asked.Options is [var one, var other]
        && (BuilderAnswerWords.Of(one.Label).FirstOrDefault(), BuilderAnswerWords.Of(other.Label).FirstOrDefault()) is ("si" or "yes", "no") or ("no", "si" or "yes");

    // «Le notti del 24 e 25, o anche quella del 26?» to who wrote «dal 24 al 26 aprile»: every answer is made of their own words, and the 25th is one of their days too.
    private static bool IsAmongTheirWords(SaidQuestion asked, string wrote)
    {
        if (asked.Options is not { Count: >= 2 } options || NumbersOf(wrote) is not { } numbers)
            return false;

        var words = WordsOf(wrote).ToHashSet(StringComparer.Ordinal);
        var periods = PeriodsOf(wrote, numbers);
        return options.All(option => WordsOf(option.Label) is var theirs && NumbersOf(option.Label) is { } counted
            && theirs.Count + counted.Count > 0
            && theirs.TrueForAll(words.Contains)
            && counted.TrueForAll(number => numbers.Exists(number.IsTheSameAs) || (number.Role is null && periods.Exists(period => period.From < number.Value && number.Value < period.To))));
    }

    // «Notti 24, 25 e 26 (checkout il 27), o solo 24 e 25?» to who wrote «dal 24 al 26»: the days are theirs, and the one after the last is the day the guest leaves.
    private static bool IsAboutTheirDays(SaidQuestion asked, string wrote)
    {
        if (asked.Options is not { Count: >= 2 } options || NumbersOf(wrote) is not { } numbers || PeriodsOf(wrote, numbers) is not { Count: > 0 } periods)
            return false;

        var words = WordsOf(wrote).ToHashSet(StringComparer.Ordinal);
        return options.All(option => NumbersOf(option.Label) is { Count: > 0 } days
            && days.TrueForAll(day => day.Role is null && periods.Exists(period => period.From <= day.Value && day.Value <= period.To + 1))
            && WordsOf(option.Label).TrueForAll(word => words.Contains(word) || OfTheCalendar.Contains(word)));
    }

    private static List<string> WordsOf(string text) => [.. ProductWords.Of(text).Where(word => !char.IsAsciiDigit(word[0]))];

    /// <returns>Nothing when a number is too long to be read: nobody can say it is one of theirs.</returns>
    private static List<Counted>? NumbersOf(string text)
    {
        var found = Digits().Matches(text);
        var numbers = new List<Counted>(found.Count);
        foreach (Match digits in found)
        {
            if (!int.TryParse(digits.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                return null;

            numbers.Add(new Counted(value, RoleOf(text, digits), digits.Index, digits.Index + digits.Length));
        }

        // «2-4 ospiti», «il 10 o il 20%»: the word after the last number says what both count.
        for (var i = numbers.Count - 2; i >= 0; i--)
        {
            if (numbers[i].Role is null && numbers[i + 1].Role is { } role && IsAList(text[numbers[i].End..numbers[i + 1].Start]))
                numbers[i] = numbers[i] with { Role = role };
        }

        return numbers;
    }

    private static string? RoleOf(string text, Match digits)
    {
        var after = text.AsSpan(digits.Index + digits.Length).TrimStart(' ');
        var before = text.AsSpan(0, digits.Index).TrimEnd(' ');
        if (after.StartsWith(Percent, StringComparison.Ordinal))
            return Percent;
        if ((after.Length > 0 && after[0] is '€' or '$') || (before.Length > 0 && before[^1] is '€' or '$'))
            return Money;
        if (after.Length == 0 || !char.IsLetter(after[0]))
            return null;

        return BuilderAnswerWords.Of(after[..Math.Min(after.Length, LongestUnit)].ToString()) switch
        {
            ["per", "cento", ..] => Percent,
            [var word, ..] => Units.GetValueOrDefault(word),
            _ => null,
        };
    }

    // A comma and «a» also come before a price, «il 24 e il 25, 140 euro»: they join nothing.
    private static bool IsAList(string between) =>
        between.Trim() is "-" or "–"
        || (between.All(letter => char.IsLetter(letter) || letter is ' ' or '\'' or '’') && BuilderAnswerWords.Of(between) is var words
            && words.Any(Joins.Contains) && words.All(word => Joins.Contains(word) || AroundADay.Contains(word)));

    // «Dal 24 al 26», «3rd to the 5th», «24-26». Two amounts, two years or the parts of a date written in digits are not days.
    private static List<(int From, int To)> PeriodsOf(string text, List<Counted> numbers)
    {
        var periods = new List<(int, int)>();
        for (var i = 1; i < numbers.Count; i++)
        {
            var (from, to) = (numbers[i - 1], numbers[i]);
            var between = text[from.End..to.Start];
            if (from.Role is null && to.Role is null && from.Value < to.Value && to.Value <= LastDayOfAMonth && !IsInADate(text, from, to)
                && (between.Trim() is "-" or "–" || UpTo.Contains(string.Join(' ', SearchText.Fold(between).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(word => !AroundADay.Contains(word))))))
            {
                periods.Add((from.Value, to.Value));
            }
        }

        return periods;
    }

    // «2026-04-24», «15:00-18:00».
    private static bool IsInADate(string text, Counted from, Counted to) =>
        (from.Start >= 2 && text[from.Start - 1] is '-' or '/' or '.' or ':' && char.IsAsciiDigit(text[from.Start - 2]))
        || (to.End + 1 < text.Length && text[to.End] is '-' or '/' or '.' or ':' && char.IsAsciiDigit(text[to.End + 1]));

    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant)]
    private static partial Regex Digits();

    private readonly record struct Counted(int Value, string? Role, int Start, int End)
    {
        public bool IsTheSameAs(Counted other) => Value == other.Value && Role == other.Role;
    }
}
