using System.Globalization;
using System.Text;

namespace Casazen.Core.Agents.Knowledge;

/// <summary>
/// Finds the texts that speak of a question by their words, without asking any AI: the same question always gives the same answer, and nothing of it leaves the server. A rare word
/// counts more than a common one, and the title more than the text.
/// </summary>
public sealed class ProductSearch<T>
{
    private const double Saturation = 1.2;
    private const double LengthWeight = 0.5;
    private const int TitleWeight = 3;
    private const double LeastOfTheBest = 0.35;
    private const double OtherWordWeight = 0.75;

    private readonly List<Entry> _entries;
    private readonly Dictionary<string, int> _spread;
    private readonly double _averageLength;

    public ProductSearch(IEnumerable<(T Item, string Title, string Text)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        _entries = [.. items.Select(item => Entry.Of(item.Item, item.Title, item.Text))];
        _spread = _entries.SelectMany(entry => entry.Words.Keys).GroupBy(word => word, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        _averageLength = _entries.Count == 0 ? 1 : Math.Max(1, _entries.Average(entry => entry.Length));
    }

    /// <param name="alsoMeant">Other words for the same things: they count less than the ones that were written.</param>
    public IReadOnlyList<T> Find(string question, int most, string? alsoMeant = null)
    {
        var words = ProductWords.Of(question).Distinct(StringComparer.Ordinal).ToList();
        var others = ProductWords.Of(alsoMeant).Distinct(StringComparer.Ordinal).Except(words, StringComparer.Ordinal).ToList();
        var scored = _entries.Select(entry => (entry.Item, Score: words.Sum(word => ScoreOf(entry, word)) + (OtherWordWeight * others.Sum(word => ScoreOf(entry, word)))))
            .Where(found => found.Score > 0).OrderByDescending(found => found.Score).ToList();
        return scored.Count == 0 ? [] : [.. scored.TakeWhile(found => found.Score >= scored[0].Score * LeastOfTheBest).Take(most).Select(found => found.Item)];
    }

    private double ScoreOf(Entry entry, string word)
    {
        if (!entry.Words.TryGetValue(word, out var times))
            return 0;

        var rarity = Math.Log(1 + ((_entries.Count - _spread[word] + 0.5) / (_spread[word] + 0.5)));
        return rarity * times * (Saturation + 1) / (times + (Saturation * (1 - LengthWeight + (LengthWeight * entry.Length / _averageLength))));
    }

    private sealed record Entry(T Item, IReadOnlyDictionary<string, int> Words, int Length)
    {
        public static Entry Of(T item, string title, string text)
        {
            var words = Enumerable.Repeat(ProductWords.Of(title), TitleWeight).SelectMany(word => word).Concat(ProductWords.Of(text)).ToList();
            return new Entry(item, words.GroupBy(word => word, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal), words.Count);
        }
    }
}

public static class ProductWords
{
    private const int Shortest = 3;

    // Words of every question, in the two languages: they would find everything.
    private static readonly HashSet<string> Empty = new(
        """
        che chi cosa come dove quando quanto quale quali perche per con del dello della dei degli delle dal dalla dai dalle nel nella nei nelle sul sulla sui sulle una uno gli non piu anche solo
        sono sia essere fare faccio fai posso puoi puo possono voglio vorrei devo deve bisogna mio mia miei mie tuo tua suo sua loro questo questa questi queste quello quella tra fra poi gia
        casazen the and for with what how where when who which why can could does did you your are have has had this that these those from into our out not all any will would should want need
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    public static IReadOnlyList<string> Of(string? text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var letter in (text ?? string.Empty).Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(letter))
                word.Append(char.ToLowerInvariant(letter));
            else if (CharUnicodeInfo.GetUnicodeCategory(letter) != UnicodeCategory.NonSpacingMark)
                Close();
        }

        Close();
        return words;

        void Close()
        {
            var whole = word.ToString();
            word.Clear();
            if (whole.Length >= Shortest && !Empty.Contains(whole))
                words.Add(Root(whole));
        }
    }

    // «Pulizia» and «pulizie», «booking» and «bookings» are the same word. More than this would join words that only look alike.
    private static string Root(string word)
    {
        var root = word is [.., 's'] && word.Length > 4 ? word[..^1] : word;
        var trimmed = root.TrimEnd('a', 'e', 'i', 'o', 'u');
        return trimmed.Length >= Shortest ? trimmed : root;
    }
}
