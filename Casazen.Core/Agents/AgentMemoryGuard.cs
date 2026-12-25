using System.Text.RegularExpressions;
using Casazen.Core.Search;
using Casazen.Core.Services;

namespace Casazen.Core.Agents;

/// <summary>
/// What a memory can never hold: identity documents, payment data, contacts, access codes, health and the other sensitive data of a person. It errs on the side of refusing: a
/// memory written in another way costs a minute, a health detail kept for years cannot be taken back.
/// </summary>
public static partial class AgentMemoryGuard
{
    public const string Payment = "payment";
    public const string Document = "document";
    public const string Contact = "contact";
    public const string Access = "access";
    public const string Health = "health";
    public const string Sensitive = "sensitive";

    public static IReadOnlyList<string> Reasons { get; } = [Payment, Document, Contact, Access, Health, Sensitive];

    private static readonly string[] HealthStems =
    [
        "allergi", "celiac", "coeliac", "intolleran", "intoleran", "malat", "diabet", "disabil", "gravid", "incinta", "pregnan", "farmac", "medicin", "medication", "depress",
        "tumor", "cancer", "epiless", "epilep", "asma", "asthma", "cardiopat", "psichiatr", "psychiatr", "terapia", "therapy", "handicap", "illness", "disease", "wheelchair",
    ];

    private static readonly string[] SensitiveStems =
    [
        "religio", "musulman", "muslim", "ebreo", "ebrea", "ebrei", "jewish", "cattolic", "catholic", "sindacat", "omosessual", "homosexual", "gay", "lesbic", "lesbian",
        "transessual", "transgender", "etnia", "etnic", "ethnic", "extracomunitar", "zingar", "criminal", "pregiudicat", "arrestat", "detenut",
    ];

    private static readonly HashSet<string> SensitiveWords = new(["politico", "politici", "political", "politics", "razza", "race"], StringComparer.Ordinal);

    /// <summary>One of <see cref="Reasons"/>, or <c>null</c> when the text can be kept.</summary>
    public static string? Refuse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        GuestMessageRules.Redact(text, out var payment);
        if (payment || CardWords().IsMatch(text))
            return Payment;
        if (FiscalCode().IsMatch(text) || DocumentNumber().IsMatch(text))
            return Document;
        if (Email().IsMatch(text) || Phone().IsMatch(text))
            return Contact;
        if (AccessCode().IsMatch(text))
            return Access;

        var folded = SearchText.Fold(text);
        var words = folded.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (folded.Contains("sedia a rotelle", StringComparison.Ordinal) || words.Any(word => word is "hiv" or "aids" || HealthStems.Any(stem => word.StartsWith(stem, StringComparison.Ordinal))))
            return Health;
        return words.Any(word => SensitiveWords.Contains(word) || SensitiveStems.Any(stem => word.StartsWith(stem, StringComparison.Ordinal))) ? Sensitive : null;
    }

    [GeneratedRegex(@"\b(?:cvv|cvc|iban|carta\s+di\s+credito|credit\s+card|numero\s+(?:della\s+)?carta|card\s+number)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CardWords();

    [GeneratedRegex(@"\b[A-Z]{6}[\dLMNPQRSTUV]{2}[A-Z][\dLMNPQRSTUV]{2}[A-Z][\dLMNPQRSTUV]{3}[A-Z]\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FiscalCode();

    // The document alone can be named («chiedi il documento all'arrivo»): with a number next to it, it is the document of somebody.
    [GeneratedRegex(
        @"\b(?:passaporto|passport|patente|licen[cs]e|carta\s+d.identit\w+|identity\s+card|document[oi]?|codice\s+fiscale|tax\s+code)\b.{0,40}?\b(?=[A-Z]*\d)[A-Z0-9]{5,}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex DocumentNumber();

    [GeneratedRegex(@"[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Email();

    [GeneratedRegex(@"(?<![\d.,])(?:(?:\+|00)\d{1,3}[\s\-.]?)?(?:3\d{2}|0\d{1,4}|\d{2,3})[\s\-./]?\d{3}[\s\-.]?\d{3,5}(?!\d)|(?<!\d)\d{3}(?:[\s\-.]\d{2,3}){2,4}(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex Phone();

    [GeneratedRegex(
        @"\b(?:password|passcode|parola\s+d.ordine)\b|\b(?:pin|codice|codici|code|combinazione|combination)\b.{0,40}?\b(?=[A-Z#*]*\d)[A-Z0-9#*]{3,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex AccessCode();
}
