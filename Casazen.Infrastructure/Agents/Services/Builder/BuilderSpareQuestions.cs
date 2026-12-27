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

    private static readonly FrozenSet<string> Months = new[]
        {
            "gennaio", "febbraio", "marzo", "aprile", "maggio", "giugno", "luglio", "agosto", "settembre", "ottobre", "novembre", "dicembre",
            "january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december",
        }.ToFrozenSet(StringComparer.Ordinal);

    // The words a question about days is asked with: «quali notti?», «fino a che giorno?», «which dates?».
    private static readonly FrozenSet<string> AsksOfDays = new[]
        {
            "notte", "notti", "giorno", "giorni", "data", "date", "periodo", "checkout", "check", "partenza", "arrivo", "quando",
            "night", "nights", "day", "days", "dates", "period", "departure", "arrival", "when",
        }.Concat(Months).ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, string> DaysAndMonths = new[]
        {
            "lunedi monday mondays", "martedi tuesday tuesdays", "mercoledi wednesday wednesdays", "giovedi thursday thursdays", "venerdi friday fridays", "sabato sabati saturday saturdays",
            "domenica domeniche sunday sundays", "gennaio january", "febbraio february", "marzo march", "aprile april", "maggio may", "giugno june", "luglio july", "agosto august",
            "settembre september", "ottobre october", "novembre november", "dicembre december",
        }
        .SelectMany(same => ProductWords.Of(same).Select(word => (Word: word, First: ProductWords.Of(same).First()))).DistinctBy(same => same.Word)
        .ToFrozenDictionary(same => same.Word, same => same.First, StringComparer.Ordinal);

    private static readonly FrozenSet<string> TheWhole = new[] { "tutto", "tutta", "intero", "intera", "whole", "entire", "all" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> BeforeAPeriod = new[] { "il", "lo", "la", "l", "di", "the", "of" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> UnitsOfTheCalendar = new[] { "nights", "days", "weeks", "months" }.ToFrozenSet(StringComparer.Ordinal);

    // What is remembered is written at once: nothing shows it before a yes.
    public static bool IsOne(SaidQuestion asked, Understanding said, string wrote) =>
        (said.Intent != Understanding.Unclear || said.Functions.Count > 0) && said.Intent != Understanding.Remember
        && (IsYesOrNo(asked) || IsAnsweredByTheirWords(asked, wrote) || (said.Once && AsksNowOrAlways(asked, wrote)));

    /// <summary>What they wrote already says it: the days they counted, the whole of the month they named.</summary>
    public static bool IsAnsweredByTheirWords(SaidQuestion asked, string wrote)
    {
        ArgumentNullException.ThrowIfNull(asked);
        return OffersTheWholeOfTheirMonth(asked, wrote) || OffersMoreThanTheySaid(asked, wrote) || OffersOnlyAPart(asked, wrote) || (SaysWhatItCounts(asked) && (IsAmongTheirWords(asked, wrote) || IsAboutTheirDays(asked, wrote)));
    }

    /// <summary>«Vuoi che applichi il nuovo prezzo?», «Confermi?»: only a yes answers it. What writes shows what changes and asks for that yes by itself.</summary>
    public static bool AsksOnlyForAYes(SaidQuestion asked)
    {
        ArgumentNullException.ThrowIfNull(asked);
        return IsYesOrNo(asked) || IsOnlyToBeSure(asked.Text);
    }

    public static bool IsOnlyToBeSure(string question) => OnlyToBeSure().IsMatch(question);

    /// <summary>
    /// «90 € è per ogni pulizia o il totale del mese?» to who wrote «alza a 90 il limite»: the limit of a flow is the most it spends each time it works, so there is nothing to
    /// choose, and the draft shows the amount before the yes.
    /// </summary>
    public static bool AsksOfTheirAmount(SaidQuestion asked, string wrote)
    {
        ArgumentNullException.ThrowIfNull(asked);
        return SaysTheAmount(wrote) && NumbersOf(wrote) is [var theirs] && NumbersOf(WithItsAnswers(asked)) is { } numbers && numbers.Exists(number => number.Value == theirs.Value);
    }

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
        if (NumbersOf(wrote) is not [{ Value: > 0, Role: null or Money } only] || only.Start == 0 || wrote[only.Start] == '0' || wrote[only.Start - 1] != ' '
            || IsOnlyComparedWith(wrote, only.Start, only.End))
        {
            return false;
        }

        if (only.Role == Money)
            return true;

        var after = wrote.AsSpan(only.End).TrimStart(' ');
        var goesOn = after.Length == 0 || after[0] is ',' or '.' or ';' or '!' or '?' or ')'
            || (char.IsLetter(after[0]) && BuilderAnswerWords.Of(after[..Math.Min(after.Length, LongestUnit)].ToString()) is [var next, ..] && AfterAnAmount.Contains(next));
        return goesOn && BuilderAnswerWords.Of(wrote[..only.Start]) is [.., var before] && BeforeAnAmount.Contains(before);
    }

    /// <summary>«Fino a 80 euro», «una notte a 70 €»: money they wrote that the work may move, so nobody asks how much. «Se supera i 500 euro» says when, and how much is still asked.</summary>
    public static bool SaysMoneyToSpend(string wrote)
    {
        ArgumentNullException.ThrowIfNull(wrote);
        return Amount().Matches(wrote).Any(number => RoleOf(wrote, number) == Money && !IsOnlyComparedWith(wrote, number.Index, number.Index + number.Length));
    }

    /// <summary>A number of theirs that can be the most a flow spends: not a count of days or of guests, not a percentage, not what something is only compared with.</summary>
    public static bool CanBeSpent(string wrote, Match number)
    {
        ArgumentNullException.ThrowIfNull(wrote);
        ArgumentNullException.ThrowIfNull(number);
        return RoleOf(wrote, number) is null or Money && !IsOnlyComparedWith(wrote, number.Index, number.Index + number.Length);
    }

    // «Quando una prenotazione supera i 500 euro ordina un cesto» says when the flow works. The same words are its limit only where the sentence sends it to a person:
    // «sopra i 100 euro chiedimi».
    private static bool IsOnlyComparedWith(string wrote, int start, int end)
    {
        if (!ComparedWith().IsMatch(wrote.AsSpan(0, start)))
            return false;

        var (from, to) = (start, end);
        while (from > 0 && !EndsASentence(wrote, from - 1))
            from--;
        while (to < wrote.Length && !EndsASentence(wrote, to))
            to++;
        return !SendsToAPerson().IsMatch(wrote.AsSpan(from, to - from));
    }

    private static bool EndsASentence(string text, int at) =>
        text[at] is '\n' or '!' or '?' or ';' || (text[at] == '.' && (at + 1 == text.Length || char.IsWhiteSpace(text[at + 1])));

    // «3», «4», «5» say nothing of what they count: they are the days of who wrote «dal 3 al 6» after «quali notti?», and the guests nobody told after «quanti ospiti?».
    private static bool SaysWhatItCounts(SaidQuestion asked) =>
        asked.Options is not { } options
        || !options.Any(option => WordsOf(option.Label).Count == 0 && NumbersOf(option.Label) is { Count: > 0 } numbers && numbers.TrueForAll(number => number.Role is null))
        || (BuilderAnswerWords.Of(asked.Text) is var words && words.Any(AsksOfDays.Contains)
            && !words.Any(word => Units.TryGetValue(word, out var role) && !UnitsOfTheCalendar.Contains(role)));

    // «Vuoi i prezzi per tutto marzo?», sì or no: the yes is how the request was read. «Vuoi che applichi il nuovo prezzo?» written without the two answers is the same
    // question, when it offers nothing else to choose.
    private static bool IsYesOrNo(SaidQuestion asked) =>
        asked.Options is [var one, var other]
            ? (BuilderAnswerWords.Of(one.Label).FirstOrDefault(), BuilderAnswerWords.Of(other.Label).FirstOrDefault()) is ("si" or "yes", "no") or ("no", "si" or "yes")
            : asked.Options is not { Count: > 0 } && AsksToGoOn().IsMatch(asked.Text) && !OffersAnother().IsMatch(asked.Text);

    // «Tutto il mese o un periodo preciso?» to who wrote «metti i prezzi consigliati per marzo»: the month they named is the period. Who wants a part of it says which.
    private static bool OffersTheWholeOfTheirMonth(SaidQuestion asked, string wrote)
    {
        var theirs = BuilderAnswerWords.Of(wrote).Where(Months.Contains).ToHashSet(StringComparer.Ordinal);
        if (theirs.Count == 0)
            return false;

        var words = BuilderAnswerWords.Of(WithItsAnswers(asked));
        for (var i = 0; i < words.Count; i++)
        {
            if (TheWhole.Contains(words[i]) && words.Skip(i + 1).SkipWhile(BeforeAPeriod.Contains).FirstOrDefault() is { } period && (period is "mese" or "month" || theirs.Contains(period)))
                return true;
        }

        return false;
    }

    // «Solo adesso, oppure ogni lunedì?» to who wrote «riempi i buchi dei prossimi due mesi»: they asked for it once, and who wants it always says so.
    private static bool AsksNowOrAlways(SaidQuestion asked, string wrote) =>
        asked.Options is [var one, var other] && !Always().IsMatch(wrote)
        && ((OnlyNow().IsMatch(one.Label) && Always().IsMatch(other.Label)) || (OnlyNow().IsMatch(other.Label) && Always().IsMatch(one.Label)));

    // «Solo lo sconto settimanale, o tutti gli sconti?» to who wrote «togli lo sconto settimanale»: one answer is what they wrote and the others are more than that.
    private static bool OffersMoreThanTheySaid(SaidQuestion asked, string wrote)
    {
        if (asked.Options is not { Count: >= 2 } options || options.Where(option => OnlyThat().IsMatch(option.Label)).ToList() is not [var theirs]
            || NumbersOf(wrote) is not { } numbers || NumbersOf(theirs.Label) is not { } counted)
        {
            return false;
        }

        var words = WordsOf(wrote).Select(InEveryLanguage).ToHashSet(StringComparer.Ordinal);
        var said = WordsOf(OnlyThat().Replace(theirs.Label, string.Empty)).ConvertAll(InEveryLanguage);
        return said.Count > 0 && said.TrueForAll(words.Contains) && counted.TrueForAll(number => numbers.Exists(number.IsTheSameAs))
            && options.All(option => option == theirs || MoreThanThat().IsMatch(option.Label));
    }

    // «Tutti gli sconti o solo alcuni?», «in questa sezione o in un'altra?»: who wanted something else would have said it, and what is about to change is shown before the yes. A
    // number of the AI's own is no answer of theirs.
    private static bool OffersOnlyAPart(SaidQuestion asked, string wrote) =>
        asked.Options is [var one, var two]
        && (AllOrPart().IsMatch($"{one.Label}\n{two.Label}") || AllOrPart().IsMatch($"{two.Label}\n{one.Label}"))
        && NumbersOf(wrote) is { } numbers && NumbersOf($"{one.Label} {two.Label}") is { } offered && offered.TrueForAll(number => numbers.Exists(theirs => theirs.Value == number.Value));

    // The question can be in another language than the request: «Sundays in July» are «la domenica di luglio».
    private static string InEveryLanguage(string word) => DaysAndMonths.GetValueOrDefault(word, word);

    private static string WithItsAnswers(SaidQuestion asked) =>
        asked.Options is { Count: > 0 } options ? $"{asked.Text} {string.Join(' ', options.Select(option => option.Label))}" : asked.Text;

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
    // «Tre notti: 24, 25 e 26» only counts them.
    private static bool IsAboutTheirDays(SaidQuestion asked, string wrote)
    {
        if (asked.Options is not { Count: >= 2 } options || NumbersOf(wrote) is not { } numbers || PeriodsOf(wrote, numbers) is not { Count: > 0 } periods)
            return false;

        var words = WordsOf(wrote).ToHashSet(StringComparer.Ordinal);
        return options.All(option => NumbersOf(option.Label) is { Count: > 0 } days
            && days.TrueForAll(day => day.Role is null && periods.Exists(period => period.From <= day.Value && day.Value <= period.To + 1))
            && WordsOf(option.Label).TrueForAll(word => words.Contains(word) || OfTheCalendar.Contains(word) || BuilderAnswerWords.NumberOf(word) is not null));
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

    [GeneratedRegex(@"\A\W*(?:sei (?:davvero |proprio )?sicur[oa]|vuoi davvero|confermi\b|are you (?:really )?sure|do you (?:really want|confirm))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OnlyToBeSure();

    [GeneratedRegex(
        @"\A\W*(?:vuoi che|procedo|procediamo|posso procedere|(?:l[oaie] )?applico|va bene se|do you want me to|would you like me to|shall i|should i|is it ok(?:ay)? (?:if|to))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AsksToGoOn();

    [GeneratedRegex(@"\b(?:o|oppure|or)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OffersAnother();

    [GeneratedRegex(@"\A\W*(?:solo|solamente|soltanto|only|just)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OnlyThat();

    [GeneratedRegex(@"\b(?:tutt[oaie]|anche|ogni|intero|intera|all|also|every|each|whole|entire)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MoreThanThat();

    [GeneratedRegex(@"\b(?:adesso|ora|oggi|(?:una|questa) volta|now|once|today|this time)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OnlyNow();

    [GeneratedRegex(
        @"\A(?:tutt[eio]\b|all\b|every\b)[^\n]*\n(?:solo|soltanto|only|just)\s+(?:alcun[ie]|qualcun[oa]|una\s+parte|some|a\s+few)\b[^\n]*\z|\A(?:solo|soltanto|only|just)\b[^\n]*\nanche\s+(?:per\s+)?altr[ie]\b[^\n]*\z|\A[^\n]+\n(?:(?:in\s+)?un'altra\s+sezione|another\s+section|(?:no,\s+)?(?:add|put|write)\s+it\s+somewhere\s+else)\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex AllOrPart();

    [GeneratedRegex(@"\b(?:ogni|sempre|automatic\w*|regolarmente|every|each|always|regularly)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Always();

    [GeneratedRegex(@"\d+(?:[.,]\d+)*", RegexOptions.CultureInvariant)]
    private static partial Regex Amount();

    // «Non più di 80» and «senza superare gli 80» are the most that may be spent, so a no before the word turns it around.
    [GeneratedRegex(
        @"(?<!\b(?:non|senza|mai|not|no|never|without|\w+n['’]t)\s+(?:\w+\s+)?)"
        + @"\b(?:super(?:a|i|ano|ino|are|ato|ata|ati|ate|asse|iore|iori)|sopra|oltre|pi[uù] di|almeno|minimo|maggior[ei] di|a partire da"
        + @"|over|above|more than|at least|exceed(?:s|ed|ing)?|greater than|higher than|minimum)"
        + @"\s+(?:(?:i|gli|le|il|lo|a|ai|agli|the)\s+|l['’]\s*)?(?:[€$]\s*)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ComparedWith();

    [GeneratedRegex(@"\b(?:chied\w*|domand\w*|conferm\w*|ferm\w+|aspett\w*|ask\w*|check with|confirm\w*|stop\w*|wait\w*)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SendsToAPerson();

    private readonly record struct Counted(int Value, string? Role, int Start, int End)
    {
        public bool IsTheSameAs(Counted other) => Value == other.Value && Role == other.Role;
    }
}
