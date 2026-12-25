using System.Globalization;
using System.Text;

namespace Casazen.Core.Assistant;

/// <summary>How the names of people are compared in a text: accents and typographic apostrophes folded, with the position of each character in the original.</summary>
public static class PersonNameText
{
    public static IReadOnlySet<string> Particles { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "de", "da", "di", "del", "della", "dei", "dal", "dalla", "van", "von", "der", "den", "des", "al", "el", "bin", "ibn",
    };

    public static (string Text, int[] Origin) Fold(string text)
    {
        var folded = new StringBuilder(text.Length);
        var origin = new List<int>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '’' or '‘' or 'ʼ' or '′')
            {
                folded.Append('\'');
                origin.Add(i);
                continue;
            }

            if (char.IsSurrogate(c) || c < 'À')
            {
                folded.Append(c);
                origin.Add(i);
                continue;
            }

            foreach (var part in c.ToString().Normalize(NormalizationForm.FormD))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(part) == UnicodeCategory.NonSpacingMark)
                    continue;

                folded.Append(part);
                origin.Add(i);
            }
        }

        return (folded.ToString(), origin.ToArray());
    }

    public static bool IsCombiningMark(char c) => CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark;
}
