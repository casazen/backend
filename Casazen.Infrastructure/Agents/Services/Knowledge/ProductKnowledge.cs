using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Knowledge;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;

namespace Casazen.Infrastructure.Agents.Services.Knowledge;

/// <summary>Put together from the catalogs the application works with: what is added to them is known here by itself, with the words the user reads on the screens.</summary>
public sealed class ProductKnowledge(IAgentToolCatalog tools, IAgentSpecialists specialists, IAgentFlowTemplates templates, IEnumerable<AgentTextSource> texts, IFeatureFlags featureFlags) : IProductKnowledge
{
    public const string FunctionPrefix = "function.";
    public const string SpecialistPrefix = "specialist.";
    public const string AutomationPrefix = "automation.";

    private readonly Dictionary<string, ProductSearch<ProductArticle>> _searches = new(StringComparer.Ordinal);

    private IReadOnlyList<ProductArticle>? _all;

    public IReadOnlyList<ProductArticle> All => _all ??= [.. Functions(), .. Specialists(), .. Automations(), .. Guide()];

    public IReadOnlyList<ProductArticle> Search(string question, string language, int most, IReadOnlyList<ProductArticle>? also = null)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(most);

        var key = language == "en" ? "en" : "it";
        var alsoMeant = ProductThesaurus.OtherWordsFor(question);
        if (also is { Count: > 0 })
            return IndexOf([.. All, .. also], key).Find(question, most, alsoMeant);
        if (!_searches.TryGetValue(key, out var search))
            _searches[key] = search = IndexOf(All, key);
        return search.Find(question, most, alsoMeant);
    }

    private static ProductSearch<ProductArticle> IndexOf(IEnumerable<ProductArticle> articles, string language) =>
        new(articles.Select(article => (article, In(article.Title, language), In(article.Text, language))));

    // A function nobody wrote about is left out: one missing text must not take the whole guide away. The tests ask for the words of every function.
    private IEnumerable<ProductArticle> Functions() =>
        tools.All.Where(tool => tool.FeatureFlag is null || featureFlags.IsOn(tool.FeatureFlag)).Select(tool =>
        {
            var name = $"AgentTool{AgentTextKeys.Pascal(tool.Name)}";
            return Words(name) is { } title && Words($"{name}Detail") is { } text ? new ProductArticle(FunctionPrefix + tool.Name, ProductArticleKind.Function, title, text) : null;
        }).OfType<ProductArticle>();

    private IEnumerable<ProductArticle> Specialists() =>
        specialists.All.Select(card => new ProductArticle(
            SpecialistPrefix + card.Key, ProductArticleKind.Specialist, card.Name, new AgentFlowText($"{card.Mission.It} {card.NeverAlone.It}", $"{card.Mission.En} {card.NeverAlone.En}")));

    private IEnumerable<ProductArticle> Automations() =>
        templates.All.Where(template => template.Flags.All(featureFlags.IsOn))
            .Select(template => new ProductArticle(AutomationPrefix + template.Key, ProductArticleKind.Automation, template.Name, template.Description));

    private IEnumerable<ProductArticle> Guide() => ProductGuide.Pieces.Select(piece => piece.ToArticle(featureFlags)).OfType<ProductArticle>();

    private static string In(AgentFlowText text, string language) => language == "en" ? text.En : text.It;

    private AgentFlowText? Words(string key) => Word(key, "it") is { } italian && Word(key, "en") is { } english ? new AgentFlowText(italian, english) : null;

    private string? Word(string key, string language) => texts.Select(source => source.Find(key, CultureInfo.GetCultureInfo(language))).FirstOrDefault(text => text is not null);
}
