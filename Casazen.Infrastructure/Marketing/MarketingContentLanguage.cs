using System.Text.RegularExpressions;
using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.Marketing;

// A campaign stores no language: what the server adds to it (the label of the link) is written in the language of its words, so an e-mail
// written in English for foreign guests does not end with an Italian button. Only words that tell the languages apart are counted.
public static partial class MarketingContentLanguage
{
    private static readonly IReadOnlyDictionary<string, HashSet<string>> Markers = new Dictionary<string, HashSet<string>>
    {
        ["it"] = ["il", "gli", "di", "che", "per", "sono", "nel", "nella", "della", "delle", "alla", "non", "più", "questo", "questa", "tua", "tuo",
            "nostra", "nostro", "nostre", "siamo", "ancora", "anche", "ogni", "tutto", "ma", "ci", "ti", "vi", "giorni", "casa"],
        ["en"] = ["the", "and", "you", "your", "for", "with", "our", "are", "this", "that", "from", "we", "will", "have", "is", "to", "of", "at",
            "be", "stay", "days", "home"],
        ["de"] = ["der", "die", "das", "und", "ist", "nicht", "mit", "für", "auf", "wir", "ein", "eine", "ihr", "ihre", "unser", "unsere", "zu",
            "den", "dem", "im", "bei", "sind", "tage"],
        ["fr"] = ["les", "des", "et", "est", "pour", "avec", "vous", "votre", "nous", "dans", "sur", "pas", "qui", "du", "aux", "notre", "nos",
            "jours", "maison"],
        ["es"] = ["el", "los", "las", "y", "es", "para", "su", "sus", "nuestra", "nuestro", "nuestros", "está", "pero", "muy", "días", "usted",
            "te", "tu"],
    };

    public static string Detect(string? text, string fallback)
    {
        var language = GuestLanguages.Normalize(fallback) ?? GuestLanguages.Default;
        if (string.IsNullOrWhiteSpace(text)) return language;
        var counts = Markers.Keys.ToDictionary(k => k, _ => 0);
        foreach (Match word in Word().Matches(Tag().Replace(text, " ")))
        {
            var value = word.Value.ToLowerInvariant();
            foreach (var (code, words) in Markers)
                if (words.Contains(value)) counts[code]++;
        }

        var ranked = counts.OrderByDescending(c => c.Value).ToList();
        // A short or mixed text proves nothing: the account's language stays.
        return ranked[0].Value >= 2 && ranked[0].Value > ranked[1].Value ? ranked[0].Key : language;
    }

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Word();
}
