using System.Globalization;
using System.Resources;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Knowledge;
using Casazen.Core.Features;
using Casazen.Core.Regulatory.GuestRegistration;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Knowledge;
using Casazen.Tests.Unit.Services;
using Casazen.Web.Resources;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Knowledge;

public class ProductKnowledgeTests
{
    private static readonly AgentFlowTemplates Templates = new();
    private static readonly AgentSpecialists Specialists = new();

    private static readonly ProductKnowledge Everything = KnowledgeWith(FeatureFlags.All);

    public static TheoryData<string> WhatTheApplicationCanDo() =>
    [
        .. AgentParts.Tools.Select(tool => ProductKnowledge.FunctionPrefix + tool.Name).Distinct(),
        .. Specialists.All.Select(card => ProductKnowledge.SpecialistPrefix + card.Key),
        .. Templates.All.Select(template => ProductKnowledge.AutomationPrefix + template.Key),
    ];

    [Theory]
    [MemberData(nameof(WhatTheApplicationCanDo))]
    public void WhatTheApplicationCanDo_IsKnown_InBothLanguages(string key)
    {
        var article = Assert.Single(Everything.All, article => article.Key == key);

        Assert.All([article.Title, article.Text], words =>
        {
            Assert.False(string.IsNullOrWhiteSpace(words.It), $"{key} has no words in Italian.");
            Assert.False(string.IsNullOrWhiteSpace(words.En), $"{key} has no words in English.");
        });
        Assert.NotEqual(article.Text.It, article.Text.En);
    }

    [Fact]
    public void Document_EverySectionIsToldOrLeftOutWithAReason()
    {
        var sections = ProductDocument.Read(ProductGuide.Document).Select(section => section.Title).ToList();
        var decided = ProductGuide.Sections.Concat(ProductGuide.LeftOut.Keys).ToList();

        Assert.True(
            sections.Except(decided).ToList() is { Count: 0 },
            "docs/documentazione-business.md has sections nobody decided about. Add each one to ProductGuide, among those told or among those left out: " + string.Join(" | ", sections.Except(decided)));
        Assert.True(decided.Except(sections).ToList() is { Count: 0 }, "ProductGuide speaks of sections the document no longer has: " + string.Join(" | ", decided.Except(sections)));
        Assert.Equal(decided.Count, decided.Distinct().Count());
    }

    [Fact]
    public void Document_ParagraphsLeftOut_AreStillThere() =>
        Assert.All(ProductGuide.LeftOutParagraphs.Keys, start => Assert.Contains("\n" + start, ProductGuide.Document.ReplaceLineEndings("\n"), StringComparison.Ordinal));

    [Fact]
    public void Document_IsTheOnePublished()
    {
        var root = RepositoryRoot();

        Assert.Equal(File.ReadAllText(Path.Combine(root, "docs", "documentazione-business.md")), ProductGuide.Document);
    }

    [Fact]
    public void Guide_IsCutIntoPiecesThatCanBeRead()
    {
        var guide = Everything.All.Where(article => article.Kind == ProductArticleKind.Guide).ToList();

        Assert.True(guide.Count > 20, $"Only {guide.Count} pieces of the guide were found.");
        Assert.All(guide, article =>
        {
            Assert.InRange(article.Text.It.Length, 40, 2_200);
            Assert.DoesNotContain("](", article.Text.It, StringComparison.Ordinal);
            Assert.DoesNotContain("**", article.Text.It, StringComparison.Ordinal);
            Assert.DoesNotContain('`', article.Text.It);
            Assert.DoesNotContain("| ", article.Text.It, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Articles_HaveAKeyOfTheirOwn() => Assert.Empty(Everything.All.GroupBy(article => article.Key).Where(same => same.Count() > 1).Select(same => same.Key));

    // The guide of the users never names them, and the staff console and the internal areas are nobody else's business.
    [Theory]
    [InlineData("ConcordatoFacile")]
    [InlineData("super admin")]
    [InlineData("Console staff")]
    [InlineData("Business plan")]
    [InlineData("pilota")]
    [InlineData("Grafana")]
    public void Articles_DoNotSpeakOfWhatIsNotForTheUsers(string words) =>
        Assert.DoesNotContain(Everything.All, article => article.Text.It.Contains(words, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void FunctionsSwitchedOff_AreNotTold()
    {
        var withoutProof = KnowledgeWith(FeatureFlags.All.Except([FeatureFlags.ServiceWorkProof, FeatureFlags.ServiceRequestWithoutProperty]));

        Assert.Contains(Everything.All, article => article.Text.It.Contains("scatta le foto richieste", StringComparison.Ordinal));
        Assert.DoesNotContain(withoutProof.All, article => article.Text.It.Contains("scatta le foto richieste", StringComparison.Ordinal));

        Assert.Contains(Everything.All, article => article.Text.It.Contains("senza immobile né prenotazione", StringComparison.Ordinal));
        Assert.DoesNotContain(withoutProof.All, article => article.Text.It.Contains("senza immobile né prenotazione", StringComparison.Ordinal));
        Assert.Contains(withoutProof.All, article => article.Text.It.Contains("Il gestore crea una richiesta per immobile", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(FeatureFlags.AgentMemory, "memoria")]
    [InlineData(FeatureFlags.AutomationSuggestions, "suggerimenti")]
    [InlineData(FeatureFlags.AgentBrowser, "siti-collegati")]
    [InlineData(FeatureFlags.AgentImprovement, "miglioramenti")]
    [InlineData(FeatureFlags.AgentDistillation, "meno-ai")]
    [InlineData(FeatureFlags.AgentMcp, "assistenti-esterni")]
    [InlineData(FeatureFlags.AgentWebhooks, "servizi-esterni")]
    public void PieceOfTheFlows_IsToldOnlyWithItsFunctionOn(string flag, string piece)
    {
        var key = $"guide.lavori-affidati-a-casazen.{piece}";

        Assert.Contains(Everything.All, article => article.Key == key);
        Assert.DoesNotContain(KnowledgeWith(FeatureFlags.All.Except([flag])).All, article => article.Key == key);
    }

    [Fact]
    public void ToolsBehindAFlagThatIsOff_AreNotTold()
    {
        var gated = AgentParts.Tools.Where(tool => tool.FeatureFlag is not null).ToList();

        Assert.All(gated, tool =>
        {
            var without = KnowledgeWith(FeatureFlags.All.Except([tool.FeatureFlag!]));
            Assert.DoesNotContain(without.All, article => article.Key == ProductKnowledge.FunctionPrefix + tool.Name);
        });
    }

    [Theory]
    [InlineData("it", "Come aggiungo un collaboratore al team?", "guide.abbonamento-e-accessi.team")]
    [InlineData("it", "quanti immobili posso avere nell'abbonamento", "guide.abbonamento-e-accessi.immobili")]
    [InlineData("it", "come funziona l'imposta di soggiorno", "guide.adempimenti-e-fiscalita-operativa.imposta-di-soggiorno")]
    [InlineData("it", "che foto deve fare chi fa le pulizie per chiudere il lavoro", "guide.community-e-rete-di-fornitori.prova-del-lavoro")]
    [InlineData("it", "chi è responsabile di un flusso", "guide.lavori-affidati-a-casazen.chi-risponde")]
    [InlineData("it", "cerca le prenotazioni di una casa", "function.bookings.search")]
    [InlineData("it", "sposta la pulizia a un altro orario", "function.cleaning.move")]
    [InlineData("en", "search the bookings of a property", "function.bookings.search")]
    [InlineData("en", "move the cleaning to another time", "function.cleaning.move")]
    [InlineData("it", "Come creo un automatismo?", "guide.lavori-affidati-a-casazen.in-breve")]
    [InlineData("en", "How do I create an automation?", "guide.comunicazione-routine-e-continuita.automazioni-di-casazen")]
    [InlineData("en", "how does the tourist tax work", "guide.adempimenti-e-fiscalita-operativa.imposta-di-soggiorno")]
    [InlineData("en", "who answers for a flow", "guide.lavori-affidati-a-casazen.chi-risponde")]
    [InlineData("en", "how do I pay a supplier", "guide.lavori-affidati-a-casazen.pagamento-del-fornitore")]
    public void Question_FindsWhatAnswersIt(string language, string question, string expected)
    {
        var found = Everything.Search(question, language, 3).Select(article => article.Key).ToList();

        Assert.True(found.Contains(expected), $"«{question}» found {string.Join(", ", found)}.");
    }

    [Theory]
    [InlineData("en", "By when do I have to report guests who stay only one night?")]
    [InlineData("it", "entro quando devo comunicare gli ospiti che restano una notte sola?")]
    [InlineData("it", "scadenza per mandare gli ospiti alla questura")]
    [InlineData("it", "entro quante ore vanno comunicati gli ospiti")]
    public void Question_OnTheRulesOfThePlace_FindsThem(string language, string question)
    {
        var found = Everything.Search(question, language, 3, RulesOfThePlaces).Select(article => article.Key).ToList();

        Assert.True(found.Contains(ProductLocalRules.GuestRulesPrefix + GuestRegistrationRegimeCatalog.ItalyCode), $"«{question}» found {string.Join(", ", found)}.");
    }

    [Theory]
    [InlineData("it", "Come aggiungo un collaboratore al team?", "guide.abbonamento-e-accessi.team")]
    [InlineData("en", "move the cleaning to another time", "function.cleaning.move")]
    public void Question_OnSomethingElse_IsNotAnsweredWithTheRulesOfThePlace(string language, string question, string expected)
    {
        var found = Everything.Search(question, language, 3, RulesOfThePlaces).Select(article => article.Key).ToList();

        Assert.Contains(expected, found);
        Assert.DoesNotContain(found, key => key.StartsWith(ProductLocalRules.GuestRulesPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public void RulesOfThePlaces_AreSaidForEveryRegime_InBothLanguages() =>
        Assert.All(GuestRegistrationRegimeCatalog.All, regime =>
        {
            var article = ProductLocalRules.ArticleOf(regime, Sentences);

            Assert.NotNull(article);
            Assert.NotEqual(article.Text.It, article.Text.En);
            Assert.NotEqual(article.Title.It, article.Title.En);
        });

    private static readonly ResourceManager Sentences = new(typeof(SharedResources).FullName!, typeof(SharedResources).Assembly);

    private static readonly IReadOnlyList<ProductArticle> RulesOfThePlaces =
        [ProductLocalRules.ArticleOf(GuestRegistrationRegimeCatalog.Italian, Sentences)!, ProductLocalRules.ArticleOf(GuestRegistrationRegimeCatalog.ForCanton("TI"), Sentences)!];

    [Theory]
    [InlineData("come funziona la tourist tax", "imposta di soggiorno")]
    [InlineData("Come creo un automatismo?", "flusso")]
    [InlineData("How do I create an automation?", "lavori affidati")]
    [InlineData("By when do I have to report guests?", "questura")]
    public void OtherWords_OfTheTrade_AreTheOnesOfTheGuide(string question, string expected) => Assert.Contains(expected, ProductThesaurus.OtherWordsFor(question), StringComparison.Ordinal);

    [Theory]
    [InlineData("the tax return of my company")]
    [InlineData("quark leptoni bosoni")]
    [InlineData("")]
    public void OtherWords_OfSomethingElse_AreNone(string question) => Assert.Empty(ProductThesaurus.OtherWordsFor(question));

    [Theory]
    [InlineData("quark leptoni bosoni")]
    [InlineData("come posso fare")]
    [InlineData("?")]
    public void Question_NothingAnswers_FindsNothing(string question) => Assert.Empty(Everything.Search(question, "it", 5));

    [Fact]
    public void Texts_InTheTwoLanguages_HaveTheSameKeys()
    {
        var (italian, english) = (KeysIn(CultureInfo.InvariantCulture), KeysIn(CultureInfo.GetCultureInfo("en")));

        Assert.NotEmpty(italian);
        Assert.Equal(italian, english);
    }

    private static List<string> KeysIn(CultureInfo culture) =>
        [.. (AgentConnectionTexts.Resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false) ?? throw new MissingManifestResourceException())
            .Cast<System.Collections.DictionaryEntry>().Select(entry => (string)entry.Key).Order(StringComparer.Ordinal)];

    private static ProductKnowledge KnowledgeWith(IEnumerable<string> flags) =>
        new(new Tools(), Specialists, Templates, AgentParts.TextSources, new TestFeatureFlags([.. flags]));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Casazen.sln")))
                return folder.FullName;
        }

        throw new InvalidOperationException("The repository was not found above the tests.");
    }

    private sealed class Tools : IAgentToolCatalog
    {
        public IReadOnlyList<AgentToolDescriptor> All { get; } = [.. AgentParts.Tools.GroupBy(tool => tool.Name).Select(versions => versions.Last())];

        public IAgentTool? Find(string name, int? version = null) => null;
    }
}
