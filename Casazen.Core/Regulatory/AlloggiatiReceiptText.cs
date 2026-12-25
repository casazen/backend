using System.Globalization;
using System.Text.RegularExpressions;

namespace Casazen.Core.Regulatory;

/// <summary>A word of a page and where it stands: the portal prints its values on top of the fixed text, so the order in the file says nothing.</summary>
public readonly record struct ReceiptWord(string Text, int Page, double Left, double Bottom, double Height);

public enum AlloggiatiReceiptState
{
    /// <summary>There is no receipt of that day in the archive.</summary>
    Missing = 0,

    /// <summary>There is one, but its number or its day cannot be read for certain.</summary>
    Unreadable = 1,

    Read = 2,
}

public readonly record struct AlloggiatiReceiptReading(AlloggiatiReceiptState State, int Count)
{
    public static AlloggiatiReceiptReading Missing => default;

    public static AlloggiatiReceiptReading Unreadable => new(AlloggiatiReceiptState.Unreadable, 0);

    public static AlloggiatiReceiptReading Of(int count) => new(AlloggiatiReceiptState.Read, count);
}

/// <summary>
/// The digital receipt of the «Servizio Alloggiati» says «ha correttamente trasmesso in data 22/04/2012 numero 45 Schedine Alloggiati alla Questura di …». It names no guest: the
/// number is all it proves, so a number that could be another one is not read at all.
/// </summary>
public static partial class AlloggiatiReceiptText
{
    private const string Subject = "schedin";
    private static readonly string[] NumberWords = ["numero", "num", "nr", "n", "n°"];
    private const int WordsBetween = 6;
    private const int DateWordsBefore = 10;

    public static AlloggiatiReceiptReading Read(IReadOnlyList<ReceiptWord> words, DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(words);

        var lines = LinesOf(words);
        var text = lines.SelectMany(line => line).ToList();
        var counts = new HashSet<int>();
        var days = new HashSet<DateOnly>();
        for (var i = 0; i < text.Count; i++)
        {
            if (!text[i].StartsWith(Subject, StringComparison.Ordinal))
                continue;

            var number = text.FindLastIndex(Math.Max(i - 1, 0), Math.Min(i, WordsBetween + 1), word => NumberWords.Contains(word));
            var between = number < 0 ? [] : NumbersIn(text[(number + 1)..i]);
            if (between.Count != 1)
                continue;

            counts.Add(between[0]);
            days.UnionWith(DatesIn(text.Take(number).TakeLast(DateWordsBefore)).TakeLast(1));
        }

        // A table, or a label followed by its value: «Numero schedine: 45».
        if (counts.Count == 0)
        {
            foreach (var line in lines.Where(line => line.Any(word => word.StartsWith(Subject, StringComparison.Ordinal))))
            {
                if (NumbersIn(line) is [var only])
                    counts.Add(only);
            }
        }

        if (counts.Count != 1)
            return AlloggiatiReceiptReading.Unreadable;
        if (days.Count == 0)
            days.UnionWith(DatesIn(text));
        return days.Contains(day) ? AlloggiatiReceiptReading.Of(counts.Single()) : AlloggiatiReceiptReading.Unreadable;
    }

    private static List<List<string>> LinesOf(IReadOnlyList<ReceiptWord> words)
    {
        var lines = new List<List<string>>();
        foreach (var page in words.Where(w => !string.IsNullOrWhiteSpace(w.Text)).GroupBy(w => w.Page).OrderBy(p => p.Key))
        {
            var line = new List<ReceiptWord>();
            foreach (var word in page.OrderByDescending(MiddleOf))
            {
                if (line.Count > 0 && MiddleOf(line[0]) - MiddleOf(word) > Math.Max(line[0].Height, word.Height) * 0.6)
                {
                    lines.Add(PartsOf(line));
                    line = [];
                }

                line.Add(word);
            }

            if (line.Count > 0)
                lines.Add(PartsOf(line));
        }

        return lines;
    }

    private static double MiddleOf(ReceiptWord word) => word.Bottom + (word.Height / 2);

    private static List<string> PartsOf(IEnumerable<ReceiptWord> line) => line
        .OrderBy(word => word.Left)
        .SelectMany(word => Glued().IsMatch(word.Text) ? Boundary().Split(word.Text) : [word.Text])
        .Select(part => part.Trim('.', ',', ':', ';', '(', ')', '"', '«', '»').ToLowerInvariant())
        .Where(part => part.Length > 0)
        .ToList();

    private static List<int> NumbersIn(IEnumerable<string> words) => words
        .Where(word => word.Length <= 5 && word.All(char.IsAsciiDigit))
        .Select(word => int.Parse(word, CultureInfo.InvariantCulture))
        .ToList();

    private static IEnumerable<DateOnly> DatesIn(IEnumerable<string> words)
    {
        foreach (var word in words)
        {
            if (DateOnly.TryParseExact(word, ["dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "dd.MM.yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                yield return day;
        }
    }

    [GeneratedRegex(@"^(\p{L}+\d+\p{L}*|\d+\p{L}+)$")]
    private static partial Regex Glued();

    [GeneratedRegex(@"(?<=\p{L})(?=\d)|(?<=\d)(?=\p{L})")]
    private static partial Regex Boundary();
}
