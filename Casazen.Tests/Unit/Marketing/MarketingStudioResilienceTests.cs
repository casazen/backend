using System.Net;
using Casazen.Core.Authorization;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class MarketingStudioResilienceTests
{
    private const string WikiUrl = "https://it.wikipedia.org/wiki/Lucca";

    [Theory]
    [InlineData("<think>The host wants a post. I will answer in JSON.</think>\n{\"subject\":\"Autunno\",\"body\":\"Testo\"}")]
    [InlineData("Ecco il contenuto richiesto:\n```json\n{\"subject\":\"Autunno\",\"body\":\"Testo\"}\n```\nFammi sapere!")]
    [InlineData("Certo! {\"subject\":\"Autunno\",\"body\":\"Testo\"} Spero vada bene.")]
    public void Parse_FindsTheJsonAnswerAfterReasoningOrProse(string answer)
    {
        var copy = MarketingStudio.Parse<StudioCopy>(answer);

        Assert.Equal("Autunno", copy.Subject);
        Assert.Equal("Testo", copy.Body);
    }

    [Fact]
    public void Parse_ReadsAListWrappedInAnObjectAndTextGivenAsParagraphs()
    {
        var events = MarketingStudio.Parse<List<LocalEvent>>("{\"events\":[{\"name\":\"Palio\",\"date\":\"2026-09-13\",\"source\":\"https://example.org\",\"description\":\"Corsa\"}]}");
        var copy = MarketingStudio.Parse<StudioCopy>("{\"subject\":\"Autunno\",\"body\":[\"Primo paragrafo.\",\"Secondo paragrafo.\"],\"keywords\":[\"lucca\",\"autunno\"]}");

        Assert.Equal("Palio", Assert.Single(events).Name);
        Assert.Equal("Primo paragrafo.\n\nSecondo paragrafo.", copy.Body);
        Assert.Equal("lucca\n\nautunno", copy.Keywords);
    }

    [Theory]
    [InlineData("<think>unfinished reasoning that never closes")]
    [InlineData("Non posso aiutarti con questa richiesta.")]
    public void Parse_RefusesAnAnswerWithoutJson(string answer)
    {
        var error = Assert.Throws<DomainRuleException>(() => MarketingStudio.Parse<StudioCopy>(answer));
        Assert.Equal("marketing_ai_invalid", error.Code);
    }

    [Fact]
    public async Task Generate_SocialPostWithoutGroupAndWithoutSubject_IsSavedWithTheHeadlineAsTitle()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        var ai = MarketingContentStudioTests.Ai("<think>ok</think>{\"headline\":\"Ottobre tra le colline\",\"body\":[\"Vendemmia e camino.\"],\"hashtags\":[\"#Lucca\"]}");
        var studio = MarketingContentStudioTests.Studio(seed.Db, ai.Object, FeatureFlags.MarketingContentStudio);

        var asset = await studio.GenerateAsync(new HostScope(seed.OrgId), new StudioBrief(seed.Property.Id, null, "instagram", "Autunno a Lucca"), CancellationToken.None);

        Assert.Null(asset.SegmentId);
        Assert.Equal("Ottobre tra le colline", asset.Subject);
    }

    [Fact]
    public async Task Generate_EmailWithoutGroup_AsksForTheGroup()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        var studio = MarketingContentStudioTests.Studio(seed.Db, MarketingContentStudioTests.Ai().Object, FeatureFlags.MarketingContentStudio);

        var error = await Assert.ThrowsAsync<DomainRuleException>(() =>
            studio.GenerateAsync(new HostScope(seed.OrgId), new StudioBrief(seed.Property.Id, null, "email", "Autunno"), CancellationToken.None));

        Assert.Equal("marketing_segment_required", error.Code);
    }

    [Fact]
    public async Task Events_WithoutWebSearch_ReadTheRecurringEventsTheTownPageNames()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        var places = new Mock<IPublicPlaceResearch>();
        places.Setup(p => p.FindEventsAsync("Lucca", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PlaceSource("Lucca", WikiUrl, "Lucca Comics & Games: festival del fumetto a fine ottobre; Luminara di Santa Croce: processione del 13 settembre")]);
        var ai = MarketingContentStudioTests.Ai("""
            [{"name":"Lucca Comics & Games","date":"2026-10-29","source":"https://it.wikipedia.org/wiki/Lucca","description":"Festival del fumetto."},
             {"name":"Sagra del tortello inventata","date":"2026-10-10","source":"https://it.wikipedia.org/wiki/Lucca","description":"Non esiste."},
             {"name":"Luminara di Santa Croce","date":"2026-09-13","source":"https://it.wikipedia.org/wiki/Lucca","description":"Fuori dal periodo."},
             {"name":"Lucca Comics & Games","date":"2026-10-30","source":"https://example.org/lucca","description":"Fonte diversa."}]
            """);
        var studio = Studio(seed, ai.Object, places.Object);

        var events = await studio.EventsAsync(new HostScope(seed.OrgId), new EventRequest(seed.Property.Id, new DateOnly(2026, 10, 1), new DateOnly(2026, 11, 30)), CancellationToken.None);

        var found = Assert.Single(events);
        Assert.Equal("Lucca Comics & Games", found.Name);
        Assert.Equal(MarketingStudio.RecurringConfidence, found.Confidence);
        Assert.Equal(WikiUrl, found.Source);
    }

    [Fact]
    public async Task Events_WithNoSourceAtAll_SayTheSearchIsUnavailable()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        var places = new Mock<IPublicPlaceResearch>();
        places.Setup(p => p.FindEventsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var studio = Studio(seed, MarketingContentStudioTests.Ai().Object, places.Object);

        var error = await Assert.ThrowsAsync<DomainRuleException>(() =>
            studio.EventsAsync(new HostScope(seed.OrgId), new EventRequest(seed.Property.Id, new DateOnly(2026, 10, 1), new DateOnly(2026, 11, 30)), CancellationToken.None));

        Assert.Equal("marketing_search_unavailable", error.Code);
    }

    [Theory]
    [InlineData("Lucca Comics & Games", "Lucca Comics & Games: festival", true)]
    [InlineData("Festa di San Paolino", "la festa patronale di san Paolino a luglio", true)]
    [InlineData("Sagra del tortello", "Lucca Comics & Games: festival", false)]
    public void NamedIn_AcceptsOnlyEventsTheExcerptMentions(string name, string excerpt, bool expected) =>
        Assert.Equal(expected, MarketingStudio.NamedIn(excerpt, name));

    [Fact]
    public void EventsOf_KeepsTheEventSectionsWithTheirSubsectionTitles()
    {
        const string article = """
            Lucca è una città della Toscana.
            == Storia ==
            Fondata dai Liguri.
            == Cultura ==
            === Musei ===
            Museo nazionale di Villa Guinigi.
            === Eventi ===
            La città ospita manifestazioni tutto l'anno.
            ==== Lucca Comics & Games ====
            Festival del fumetto a fine ottobre.
            ==== Luminara di Santa Croce ====
            Processione del 13 settembre.
            === Cucina ===
            Buccellato.
            == Economia ==
            Industria cartaria.
            """;

        var events = WikipediaPlaceResearch.EventsOf(article);

        Assert.NotNull(events);
        Assert.Contains("Lucca Comics & Games: Festival del fumetto a fine ottobre", events);
        Assert.Contains("Luminara di Santa Croce: Processione del 13 settembre", events);
        Assert.DoesNotContain("Buccellato", events);
        Assert.DoesNotContain("Villa Guinigi", events);
        Assert.Null(WikipediaPlaceResearch.EventsOf("== Storia ==\nFondata dai Liguri."));
    }

    [Fact]
    public void WebSearch_UsesItsOwnProviderWhenTheChatProviderHasNoSearchTool()
    {
        var compatible = new AiOptions { Provider = AiOptions.CompatibleProvider, ApiKey = "chat-key", Model = "qwen" };
        Assert.Null(DeepSeekWebSearchClient.Resolve(compatible));

        compatible.WebSearch = new AiWebSearchOptions { Provider = "DeepSeek", ApiKey = "search-key" };
        Assert.Equal(new WebSearchTarget(DeepSeekWebSearchClient.DeepSeekBaseUrl, "search-key", DeepSeekWebSearchClient.DefaultDeepSeekModel),
            DeepSeekWebSearchClient.Resolve(compatible));

        compatible.WebSearch = new AiWebSearchOptions { Provider = "Anthropic", ApiKey = "search-key" };
        Assert.Null(DeepSeekWebSearchClient.Resolve(compatible));
        compatible.WebSearch.Model = "claude-model";
        Assert.Equal(new WebSearchTarget(DeepSeekWebSearchClient.AnthropicBaseUrl, "search-key", "claude-model"), DeepSeekWebSearchClient.Resolve(compatible));

        compatible.WebSearch = new AiWebSearchOptions { Provider = "OpenAI", ApiKey = "search-key", Model = "gpt" };
        Assert.Null(DeepSeekWebSearchClient.Resolve(compatible));
        compatible.WebSearch = new AiWebSearchOptions { Provider = "DeepSeek", ApiKey = "search-key", BaseUrl = "http://insecure.example.org" };
        Assert.Null(DeepSeekWebSearchClient.Resolve(compatible));

        var deepSeek = new AiOptions { Provider = AiOptions.DeepSeekProvider, ApiKey = "chat-key", Model = "deepseek-v4-flash" };
        Assert.Equal(new WebSearchTarget(DeepSeekWebSearchClient.DeepSeekBaseUrl, "chat-key", "deepseek-v4-flash"), DeepSeekWebSearchClient.Resolve(deepSeek));
        Assert.Equal("search-key", AiOptionsMerger.Clone(compatible).WebSearch.ApiKey);
    }

    [Fact]
    public void InterestEvidence_MatchesWordFormsButNotLookAlikes()
    {
        var evidence = MarketingGuestCategoryService.Evidence(["Bellissimi concerti in piazza", "Il maresciallo ci ha aiutati", "Spiagge stupende e terme vicine"]);

        Assert.Equal(1, evidence["music"]);
        Assert.Equal(1, evidence["beach"]);
        Assert.Equal(1, evidence["wellness"]);
        Assert.Equal(3, evidence.Count);
    }

    private static MarketingStudio Studio(MarketingContentStudioTests.Seed seed, IAiProvider ai, IPublicPlaceResearch places)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var campaigns = Casazen.Tests.Unit.Services.CampaignServiceTests.NewService(seed.Db, Mock.Of<IEmailService>(),
            Casazen.Tests.Unit.Services.CampaignServiceTests.Links());
        var openEvents = new MarketingOpenEvents(new HttpClient(new NotFound()) { BaseAddress = new Uri("https://opendata.example.org/") },
            NullLogger<MarketingOpenEvents>.Instance);
        return new MarketingStudio(seed.Db, ai, Mock.Of<IWebSearchClient>(), null!, new MarketingAiQuota(seed.Db, config, TimeProvider.System), config, campaigns,
            TimeProvider.System, openEvents, new MarketingContentStudioTests.Flags(FeatureFlags.MarketingContentStudio), places);
    }

    private sealed class NotFound : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
