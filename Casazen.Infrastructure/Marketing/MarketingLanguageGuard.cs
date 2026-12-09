using System.Text.RegularExpressions;
using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.Marketing;

// The models drift into English inside an Italian text («ti mette around le spalle»), usually when the notes or the event are in English.
// The prompt names the one language to write in, and a cheap check of the answer asks once more when it holds words that only the other
// language uses.
public static partial class MarketingLanguageGuard
{
    private static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>
    {
        ["it"] = "Italian",
        ["en"] = "English",
        ["de"] = "German",
        ["fr"] = "French",
        ["es"] = "Spanish",
    };

    // Function words of one language that never stand alone in a text of the other: a loanword such as «weekend» or «relax» is no sign.
    private static readonly IReadOnlyDictionary<string, HashSet<string>> Foreign = new Dictionary<string, HashSet<string>>
    {
        ["it"] = ["the", "and", "with", "your", "you", "around", "of", "for", "this", "that", "from", "into", "our", "while", "just", "between",
            "through", "where", "when", "will", "are", "is", "which", "what", "its", "their", "has", "have", "been"],
        ["en"] = ["il", "lo", "gli", "della", "delle", "degli", "dello", "che", "nel", "nella", "sul", "sulla", "una", "uno", "sono", "anche",
            "molto", "più", "dove", "quando", "questo", "questa", "ogni", "tra", "ancora", "siamo", "vostra", "vostro", "tua", "tuo"],
    };

    // Phrases that keep their English words in Italian copy.
    private static readonly string[] Idioms = ["bed and breakfast", "food and wine", "bed & breakfast"];

    private static readonly (string Code, Regex Pattern)[] Requests =
    [
        ("en", EnglishRequest()),
        ("de", GermanRequest()),
        ("fr", FrenchRequest()),
        ("es", SpanishRequest()),
        ("it", ItalianRequest()),
    ];

    public static string NameOf(string language) => Names.GetValueOrDefault(language, "Italian");

    // The language a brief or an instruction asks for («in inglese», «translate into German»), else the fallback.
    public static string Requested(string? text, string fallback)
    {
        var language = GuestLanguages.Normalize(fallback) is { } normalized && Names.ContainsKey(normalized) ? normalized : GuestLanguages.Default;
        if (string.IsNullOrWhiteSpace(text)) return language;
        var asked = Requests.Where(r => r.Pattern.IsMatch(text)).Select(r => r.Code).Distinct().ToList();
        if (asked.Count == 1) return asked[0];
        var target = Requests.Where(r => asked.Contains(r.Code))
            .Select(r => (r.Code, Match: TargetPrefix().Matches(text).FirstOrDefault(m => r.Pattern.IsMatch(m.Groups["word"].Value))))
            .Where(r => r.Match is not null).Select(r => r.Code).Distinct().ToList();
        return target.Count == 1 ? target[0] : language;
    }

    public static string Rule(string language) => $"""

        Output language: {NameOf(language)}. Write every field (subject, headline, preheader, body, callToAction, html) only in {NameOf(language)}.
        Never mix languages, not even a single word: translate into {NameOf(language)} any note, event description or brief written in another
        language, and keep only proper nouns (names of homes, places, events, people, brands) as they are.
        """;

    public static string Retry(string language, IReadOnlyCollection<string> words) => $"""

        Your previous answer mixed languages (it contained {string.Join(", ", words.Select(w => $"\"{w}\""))}). Write the whole answer again only in
        {NameOf(language)}.
        """;

    // The words of the other language found in the fields the guest reads. Hashtags and the names given in keep are not checked.
    public static IReadOnlyList<string> ForeignWords(string language, IEnumerable<string?> keep, params string?[] fields)
    {
        if (!Foreign.TryGetValue(language, out var foreign)) return [];
        var text = string.Join('\n', fields.Where(f => !string.IsNullOrWhiteSpace(f)));
        if (text.Length == 0) return [];
        text = Tag().Replace(text, " ");
        text = Hashtag().Replace(text, " ");
        foreach (var phrase in keep.Concat(Idioms).Where(p => !string.IsNullOrWhiteSpace(p)).OrderByDescending(p => p!.Length))
            text = text.Replace(phrase!.Trim(), " ", StringComparison.OrdinalIgnoreCase);
        return Word().Matches(text).Select(m => m.Value.ToLowerInvariant()).Where(foreign.Contains).Distinct().ToList();
    }

    [GeneratedRegex(@"\b(inglese|english|anglais|inglés|ingles|englisch)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EnglishRequest();

    [GeneratedRegex(@"\b(tedesco|german|deutsch|allemand|alemán|aleman)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GermanRequest();

    [GeneratedRegex(@"\b(francese|french|français|francais|französisch|francés|frances)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FrenchRequest();

    [GeneratedRegex(@"\b(spagnolo|spanish|español|espanol|spanisch|espagnol)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpanishRequest();

    [GeneratedRegex(@"\b(italiano|italian|italienisch|italien)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ItalianRequest();

    [GeneratedRegex(@"\b(?:in|into|to|a|verso|auf|en)\s+(?<word>\p{L}+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TargetPrefix();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"#\w+")]
    private static partial Regex Hashtag();

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Word();
}
