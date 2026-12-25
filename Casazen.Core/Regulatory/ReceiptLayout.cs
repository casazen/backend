using System.Text.RegularExpressions;

namespace Casazen.Core.Regulatory;

/// <summary>A word of a page and where it stands: the portal prints its values on top of the fixed text, so the order in the file says nothing.</summary>
public readonly record struct ReceiptWord(string Text, int Page, double Left, double Bottom, double Height);

/// <summary>The words of a receipt as an eye reads them: line by line from the top, in lower case, without punctuation around them.</summary>
public static partial class ReceiptLayout
{
    public static IReadOnlyList<IReadOnlyList<ReceiptWord>> LinesOf(IReadOnlyList<ReceiptWord> words)
    {
        ArgumentNullException.ThrowIfNull(words);

        var lines = new List<IReadOnlyList<ReceiptWord>>();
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

    private static List<ReceiptWord> PartsOf(IEnumerable<ReceiptWord> line) => line
        .OrderBy(word => word.Left)
        .SelectMany(word => (Glued().IsMatch(word.Text) ? Boundary().Split(word.Text) : [word.Text]).Select(part => word with { Text = part }))
        .Select(part => part with { Text = part.Text.Trim('.', ',', ':', ';', '(', ')', '"', '«', '»').ToLowerInvariant() })
        .Where(part => part.Text.Length > 0)
        .ToList();

    [GeneratedRegex(@"^(\p{L}+\d+\p{L}*|\d+\p{L}+)$")]
    private static partial Regex Glued();

    [GeneratedRegex(@"(?<=\p{L})(?=\d)|(?<=\d)(?=\p{L})")]
    private static partial Regex Boundary();
}
