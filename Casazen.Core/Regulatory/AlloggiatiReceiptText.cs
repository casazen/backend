using System.Globalization;

namespace Casazen.Core.Regulatory;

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
public static class AlloggiatiReceiptText
{
    private const string Subject = "schedin";
    private static readonly string[] NumberWords = ["numero", "num", "nr", "n", "n°"];
    private const int WordsBetween = 6;
    private const int DateWordsBefore = 10;

    public static AlloggiatiReceiptReading Read(IReadOnlyList<ReceiptWord> words, DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(words);

        var lines = ReceiptLayout.LinesOf(words).Select(line => line.Select(word => word.Text).ToList()).ToList();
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
}
