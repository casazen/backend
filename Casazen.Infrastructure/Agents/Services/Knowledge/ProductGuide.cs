using System.Reflection;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Knowledge;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;

namespace Casazen.Infrastructure.Agents.Services.Knowledge;

/// <summary>
/// The published description of how the work is done with CasaZen (docs/documentazione-business.md, put in the assembly by the build). Every section is either told or left out with a
/// reason: a new one makes the tests fail until somebody chooses.
/// </summary>
public static class ProductGuide
{
    public const string ResourceName = "Casazen.Infrastructure.Agents.documentazione-business.md";

    private const string KeyPrefix = "guide.";
    private const string RestOfTheSection = "in-breve";

    private static readonly string[] Told =
    [
        "Abbonamento e accessi",
        "Affitti brevi · Vendita e soggiorno",
        "Adempimenti e fiscalità operativa",
        "Incassi e rendicontazione Agency",
        "Community e rete di fornitori",
        "Comunicazione, routine e continuità",
        "Lavori affidati a CasaZen",
    ];

    public static IReadOnlyDictionary<string, string> LeftOut { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["CasaZen · Documentazione di business"] = "The version of the document and who it is for.",
        ["Dalla vendita all’avvio operativo"] = "How CasaZen sells and starts a new customer: it is work of its staff.",
        ["Conservazione delle fatture emesse da CasaZen"] = "The invoices of the platform: only its staff works on them.",
        ["Affitti lunghi · Dal contratto alla chiusura"] = "The long rentals are for internal use only: no customer can open them yet.",
        ["Dalla vetrina alla prenotazione diretta del fornitore"] = "The console of the suppliers, who have no agents.",
        ["Fatturazione dei fornitori"] = "The console of the suppliers, who have no agents.",
        ["Punti da confermare sui lavori affidati"] = "What CasaZen still has to try or to decide: it is work of its staff.",
        ["Verifica delle integrazioni"] = "The console of the staff of the platform.",
    };

    /// <summary>Paragraphs of a section that is told, by their first words.</summary>
    public static IReadOnlyDictionary<string, string> LeftOutParagraphs { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Il fornitore entra con contatto diretto"] = "How CasaZen finds the suppliers, with rules still to be approved.",
        ["L’obiettivo commerciale è"] = "A goal of CasaZen, not something the product does.",
        ["Per monitorare l’operatività"] = "How CasaZen follows its customers.",
    };

    public static IReadOnlyList<string> Sections => Told;

    public static string Document { get; } = ReadDocument();

    public static IReadOnlyList<ProductGuidePiece> Pieces { get; } = [.. PiecesOf(Document)];

    public static IEnumerable<ProductGuidePiece> PiecesOf(string document) =>
        ProductDocument.Read(document).Where(section => Told.Contains(section.Title, StringComparer.Ordinal)).SelectMany(PiecesOf);

    private static IEnumerable<ProductGuidePiece> PiecesOf(ProductDocumentSection section)
    {
        var pieces = section.Pieces.Where(piece => !LeftOutParagraphs.Keys.Any(start => piece.Markdown.StartsWith(start, StringComparison.Ordinal))).ToList();
        var key = KeyPrefix + ProductDocument.SlugOf(section.Title);
        foreach (var piece in pieces.Where(piece => piece.Lead is not null))
            yield return new ProductGuidePiece($"{key}.{ProductDocument.SlugOf(piece.Lead!)}", $"{section.Title} · {piece.Lead}", piece.Markdown);

        var rest = string.Join(' ', pieces.Where(piece => piece.Lead is null).Select(piece => piece.Markdown));
        if (rest.Length > 0)
            yield return new ProductGuidePiece($"{key}.{RestOfTheSection}", section.Title, rest);
    }

    private static string ReadDocument()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName) ?? throw new InvalidOperationException($"{ResourceName} is not in the assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

public sealed partial record ProductGuidePiece(string Key, string Title, string Markdown)
{
    /// <summary>
    /// The words as they are true today: what a function switched off would do is not told. A function named in the first sentence is what the whole piece is about; one named later is
    /// about its own sentence.
    /// </summary>
    public ProductArticle? ToArticle(IFeatureFlags featureFlags)
    {
        ArgumentNullException.ThrowIfNull(featureFlags);

        var sentences = Sentence().Split(Markdown);
        if (!IsTrue(sentences[0], featureFlags))
            return null;

        var words = ProductDocument.Plain(string.Join(' ', sentences.Where(sentence => IsTrue(sentence, featureFlags)).Select(WithoutFlag)));
        return new ProductArticle(Key, ProductArticleKind.Guide, new AgentFlowText(Title, Title), new AgentFlowText(words, words), ItalianOnly: true);
    }

    private static bool IsTrue(string sentence, IFeatureFlags featureFlags) =>
        Code().Matches(sentence).Select(match => match.Groups["name"].Value).Where(name => FeatureFlags.All.Contains(name, StringComparer.Ordinal)).All(featureFlags.IsEnabled);

    private static string WithoutFlag(string sentence)
    {
        var words = WithFlag().Replace(sentence, string.Empty);
        return words.Length == sentence.Length || words.Length == 0 ? sentence : char.ToUpperInvariant(words[0]) + words[1..];
    }

    [GeneratedRegex(@"(?<=[.!?])[ \t]+(?=\p{Lu}|\[|\*\*)")]
    private static partial Regex Sentence();

    [GeneratedRegex("`(?<name>[^`]+)`")]
    private static partial Regex Code();

    [GeneratedRegex(@"\ACon il flag `[^`]+` attivo,?[ \t]+")]
    private static partial Regex WithFlag();
}
