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

    private static readonly FrozenSet<string> UpTo = new[] { "al", "all", "a", "to", "until", "till", "through", "fino al", "fino a" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> AroundADay = new[] { "st", "nd", "rd", "th", "il", "l", "the" }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsOne(SaidQuestion asked, Understanding said, string wrote) =>
        (said.Intent != Understanding.Unclear || said.Functions.Count > 0) && (IsYesOrNo(asked) || IsAmongTheirWords(asked, wrote));

    // «Vuoi i prezzi per tutto marzo?», sì or no: the yes is how the request was read.
    private static bool IsYesOrNo(SaidQuestion asked) =>
        asked.Options is [var one, var other]
        && (BuilderAnswerWords.Of(one.Label).FirstOrDefault(), BuilderAnswerWords.Of(other.Label).FirstOrDefault()) is ("si" or "yes", "no") or ("no", "si" or "yes");

    // «Le notti del 24 e 25, o anche quella del 26?» to who wrote «dal 24 al 26 aprile»: every answer is made of their own words, and the 25th is one of their days too.
    private static bool IsAmongTheirWords(SaidQuestion asked, string wrote)
    {
        if (asked.Options is not { Count: >= 2 } options)
            return false;

        var words = WordsOf(wrote).ToHashSet(StringComparer.Ordinal);
        var numbers = NumbersOf(wrote);
        var periods = PeriodsOf(wrote);
        return options.All(option => WordsOf(option.Label) is var theirs && NumbersOf(option.Label) is var counted
            && theirs.Count + counted.Count > 0
            && theirs.TrueForAll(words.Contains)
            && counted.TrueForAll(number => numbers.Contains(number) || periods.Exists(period => period.From < number && number < period.To)));
    }

    private static List<string> WordsOf(string text) => [.. ProductWords.Of(text).Where(word => !char.IsAsciiDigit(word[0]))];

    private static List<int> NumbersOf(string text) =>
        [.. Digits().Matches(text).Select(digits => int.TryParse(digits.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : -1)];

    // «Dal 24 al 26», «3rd to the 5th», «24-26». Two amounts or two years are not days.
    private static List<(int From, int To)> PeriodsOf(string text)
    {
        var periods = new List<(int, int)>();
        var found = Digits().Matches(text);
        for (var i = 1; i < found.Count; i++)
        {
            var between = text[(found[i - 1].Index + found[i - 1].Length)..found[i].Index];
            if (int.TryParse(found[i - 1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var from) && int.TryParse(found[i].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var to)
                && from < to && to <= LastDayOfAMonth && (between.Trim() is "-" or "–" || UpTo.Contains(string.Join(' ', SearchText.Fold(between).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(word => !AroundADay.Contains(word))))))
            {
                periods.Add((from, to));
            }
        }

        return periods;
    }

    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant)]
    private static partial Regex Digits();
}
