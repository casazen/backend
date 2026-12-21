using System.Net;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class MarketingStudioResilienceTests
{
    private const string WikiUrl = "https://it.wikipedia.org/wiki/Lucca";

    private const string EmailCopy = """
        {"subject":"Il tuo autunno a Lucca","headline":"Torna a casa, in Toscana","preheader":"Un weekend lento ti aspetta","body":"Ciao!\n\nAbbiamo acceso il camino.",
         "callToAction":"Scopri le date","hashtags":"","keywords":"","audience":"","budget":""}
        """;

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

    private const string LuccaExcerpt = "Lucca Comics & Games: festival del fumetto a fine ottobre; Luminara di Santa Croce: processione del 13 settembre; manifestazioni tutto l'anno";
    private const string PatronExcerpt = "Festa patronale di San Rocco con la processione della statua; Palio dei rioni";

    [Theory]
    [InlineData("Lucca Comics & Games", "Lucca Comics & Games: festival", "Lucca", true)]
    [InlineData("Festa di San Paolino", "la festa patronale di san Paolino a luglio", "Lucca", true)]
    [InlineData("Luminara di Santa Croce", LuccaExcerpt, "Lucca", true)]
    [InlineData("Festa di Sant'Agata", "la festa di sant’Àgata il 5 febbraio", "Catania", true)]
    [InlineData("Palio di Siena", "Il Palio di Siena si corre il 2 luglio e il 16 agosto", "Siena", true)]
    [InlineData("Sagra del tortello", "Lucca Comics & Games: festival", "Lucca", false)]
    [InlineData("Lucca Jazz Festival", LuccaExcerpt, "Lucca", false)]
    [InlineData("Sagra di Lucca", LuccaExcerpt, "Lucca", false)]
    [InlineData("Festival delle Luci di Lucca", LuccaExcerpt, "Lucca", false)]
    [InlineData("Santa Croce Wine Festival", LuccaExcerpt, "Lucca", false)]
    [InlineData("Natale a Lucca", LuccaExcerpt, "Lucca", false)]
    [InlineData("Festa del Vino", LuccaExcerpt, "Lucca", false)]
    [InlineData("Festa della Birra", PatronExcerpt, "Montepulciano", false)]
    [InlineData("Festa dell'Uva", PatronExcerpt, "Montepulciano", false)]
    [InlineData("Palio di Ferragosto", PatronExcerpt, "Montepulciano", false)]
    [InlineData("Carnevale", "A febbraio si tiene il Carnevale, con carri allegorici", "Viareggio", true)]
    [InlineData("Luminara", LuccaExcerpt, "Lucca", true)]
    [InlineData("Carnevale", LuccaExcerpt, "Lucca", false)]
    [InlineData("Lucca", LuccaExcerpt, "Lucca", false)]
    public void NamedIn_AcceptsOnlyEventsTheExcerptMentions(string name, string excerpt, string town, bool expected) =>
        Assert.Equal(expected, MarketingStudio.NamedIn(excerpt, name, town));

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

        var aiTurnedOff = new AiOptions { Provider = AiOptions.StubProvider, WebSearch = new AiWebSearchOptions { Provider = "DeepSeek", ApiKey = "search-key" } };
        Assert.Null(DeepSeekWebSearchClient.Resolve(aiTurnedOff));
    }

    [Fact]
    public void InterestEvidence_MatchesWordFormsButNotLookAlikes()
    {
        var evidence = MarketingGuestCategoryService.Evidence(["Bellissimi concerti in piazza", "Il maresciallo ci ha aiutati", "Spiagge stupende e terme vicine",
            "Naturalmente torneremo!", "Appartamento con tanta luce naturale", "Acqua naturale in frigo e prodotti naturali a colazione"]);

        Assert.Equal(1, evidence["music"]);
        Assert.Equal(1, evidence["beach"]);
        Assert.Equal(1, evidence["wellness"]);
        Assert.Equal(3, evidence.Count);
        Assert.Equal(2, MarketingGuestCategoryService.Evidence(["Una passeggiata nella natura", "Un'oasi naturalistica"])["nature"]);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("timeout")]
    [InlineData("not json")]
    [InlineData("budget")]
    public async Task Events_KeepTheOfficialEventsWhenTheFallbackFails_AndDoNotKeepThatAnswer(string failure)
    {
        var seed = await SeedInSouthTyrolAsync();
        var ai = new Mock<IAiProvider>();
        var call = ai.Setup(s => s.GenerateAsync(It.IsAny<AiRequest>(), It.IsAny<AiModelTier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()));
        _ = failure switch
        {
            "http" => call.ThrowsAsync(new HttpRequestException("503")),
            "timeout" => call.ThrowsAsync(new TaskCanceledException("timeout", new TimeoutException())),
            "budget" => call.ThrowsAsync(new AiBudgetExceededException()),
            _ => call.ReturnsAsync(new AiGenerationResult("Non trovo eventi.", 1, 1, AiModelTier.Economy, false)),
        };
        var studio = Studio(seed, ai.Object, TownPage().Object, openData: new OfficialEvents());

        var events = await studio.EventsAsync(new HostScope(seed.OrgId), Autumn(seed), CancellationToken.None);

        Assert.Equal("Törggelen", Assert.Single(events).Name);
        Assert.Empty(seed.Db.MarketingEventSearches);
    }

    [Fact]
    public async Task Events_DropOnlyTheEventWhoseDateCannotBeRead()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        var ai = MarketingContentStudioTests.Ai($$"""
            [{"name":"Lucca Comics & Games","date":"2026-10","source":"{{WikiUrl}}","description":"Solo il mese."},
             {"name":"Luminara di Santa Croce","date":"2026-10-13","source":"{{WikiUrl}}","description":"Processione."}]
            """);
        var studio = Studio(seed, ai.Object, TownPage().Object);

        var events = await studio.EventsAsync(new HostScope(seed.OrgId), Autumn(seed), CancellationToken.None);

        Assert.Equal("Luminara di Santa Croce", Assert.Single(events).Name);
    }

    [Fact]
    public async Task Events_FallBackWhenTheConfiguredWebSearchFails_AndKeepOnlyACompleteAnswer()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        var web = new Mock<IWebSearchClient>();
        web.Setup(w => w.IsConfiguredAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var ai = MarketingContentStudioTests.Ai($$"""[{"name":"Lucca Comics & Games","date":"2026-10-29","source":"{{WikiUrl}}","description":"Fumetti."}]""");
        var studio = Studio(seed, ai.Object, TownPage().Object, web.Object);

        var events = await studio.EventsAsync(new HostScope(seed.OrgId), Autumn(seed), CancellationToken.None);

        Assert.Equal("Lucca Comics & Games", Assert.Single(events).Name);
        Assert.Empty(seed.Db.MarketingEventSearches);

        web.Setup(w => w.SearchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("""[{"name":"Lucca Comics & Games","date":"2026-10-29","source":"https://www.luccacomicsandgames.com","description":"Fumetti.","confidence":"confirmed"}]""");
        events = await studio.EventsAsync(new HostScope(seed.OrgId), Autumn(seed), CancellationToken.None);

        Assert.Equal("confirmed", Assert.Single(events).Confidence);
        Assert.Single(seed.Db.MarketingEventSearches);
    }

    [Fact]
    public async Task Events_WhenTheConfiguredSearchFailsAndNothingIsFound_SayTheSearchIsUnavailable()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        var web = new Mock<IWebSearchClient>();
        web.Setup(w => w.IsConfiguredAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var studio = Studio(seed, MarketingContentStudioTests.Ai("[]").Object, TownPage().Object, web.Object);

        var error = await Assert.ThrowsAsync<DomainRuleException>(() => studio.EventsAsync(new HostScope(seed.OrgId), Autumn(seed), CancellationToken.None));

        Assert.Equal("marketing_search_unavailable", error.Code);
    }

    [Fact]
    public async Task Events_WhenNoDateOfTheWebSearchAnswerCanBeRead_FallBackAndDoNotKeepThatAnswer()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        var web = new Mock<IWebSearchClient>();
        web.Setup(w => w.IsConfiguredAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        web.Setup(w => w.SearchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync("""
            [{"name":"Lucca Film Festival","date":"2026-10","source":"https://www.luccafilmfestival.it","description":"Solo il mese."},
             {"name":"Murabilia","date":null,"source":"https://www.murabilia.com","description":"Senza data."}]
            """);
        var ai = MarketingContentStudioTests.Ai($$"""[{"name":"Lucca Comics & Games","date":"2026-10-29","source":"{{WikiUrl}}","description":"Fumetti."}]""");
        var studio = Studio(seed, ai.Object, TownPage().Object, web.Object);

        var events = await studio.EventsAsync(new HostScope(seed.OrgId), Autumn(seed), CancellationToken.None);

        var found = Assert.Single(events);
        Assert.Equal("Lucca Comics & Games", found.Name);
        Assert.Equal(MarketingStudio.RecurringConfidence, found.Confidence);
        Assert.Empty(seed.Db.MarketingEventSearches);
    }

    [Fact]
    public async Task Discover_WhenTheSearchOfOneHomeFindsNothing_GoesOnWithTheOthersAndTriesAgainTheNextDay()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        seed.Db.Properties.Add(new Property { OrgId = seed.OrgId, OwnerId = "host", Name = "Casa Pisa", City = "Pisa", Country = "IT" });
        await seed.Db.SaveChangesAsync();
        var web = new Mock<IWebSearchClient>();
        web.Setup(w => w.IsConfiguredAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var places = TownPage();
        var studio = Studio(seed, MarketingContentStudioTests.Ai("[]", "[]").Object, places.Object, web.Object);
        var settings = seed.Db.MarketingStudioSettings.Single();
        var before = DateTime.UtcNow;

        await studio.DiscoverAsync(settings, CancellationToken.None);

        places.Verify(p => p.FindEventsAsync("Lucca", It.IsAny<CancellationToken>()), Times.Once);
        places.Verify(p => p.FindEventsAsync("Pisa", It.IsAny<CancellationToken>()), Times.Once);
        Assert.InRange(settings.NextEventSearchAt!.Value, before.AddDays(1), before.AddDays(2));
        Assert.Empty(seed.Db.MarketingAssets);
        Assert.Empty(seed.Db.MarketingEventSearches);
    }

    [Fact]
    public void WebSearchAnswer_SplitIntoCitedBlocks_IsReadAsOneAnswer()
    {
        const string response = """
            {"content":[
              {"type":"server_tool_use","id":"t1","name":"web_search","input":{"query":"eventi Lucca"}},
              {"type":"web_search_tool_result","tool_use_id":"t1","content":[]},
              {"type":"text","text":"[{\"name\":\"Palio\",\"date\":\"2026-09-13\",\"source\":\"https://example.org\",\"description\":\""},
              {"type":"text","text":"Corsa dei cavalli","citations":[{"type":"web_search_result_location","url":"https://example.org"}]},
              {"type":"text","text":"\"}]"}]}
            """;

        var (events, dropped) = MarketingStudio.ParseEvents(DeepSeekWebSearchClient.ExtractTextContent(response)!);

        Assert.Equal("Corsa dei cavalli", Assert.Single(events).Description);
        Assert.Equal(0, dropped);
    }

    [Fact]
    public async Task WebSearch_ThatTimesOut_AnswersNothingInsteadOfFailing()
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new TimesOut()));
        var settings = new Mock<IAiRuntimeSettings>();
        settings.Setup(s => s.GetEffectiveAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiOptions { Provider = AiOptions.DeepSeekProvider, ApiKey = "chat-key", Model = "deepseek-v4-flash" });
        var budget = new Mock<IAiBudgetGuard>();
        budget.Setup(b => b.ReserveAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AiBudgetReservation(Guid.NewGuid(), 10));
        var client = new DeepSeekWebSearchClient(factory.Object, settings.Object, budget.Object, NullLogger<DeepSeekWebSearchClient>.Instance);

        Assert.Null(await client.SearchAsync("eventi a Lucca"));
        Assert.True(await client.IsConfiguredAsync());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Generate_FromARecurringEvent_TellsTheAiItsDateIsOnlyIndicative(bool recurring, bool contentStudio)
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        AiRequest? sent = null;
        var ai = new Mock<IAiProvider>();
        ai.Setup(s => s.GenerateAsync(It.IsAny<AiRequest>(), It.IsAny<AiModelTier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AiRequest, AiModelTier, string, CancellationToken>((request, _, _, _) => sent = request)
            .ReturnsAsync(new AiGenerationResult(EmailCopy, 1, 1, AiModelTier.Standard, false));
        var studio = contentStudio
            ? MarketingContentStudioTests.Studio(seed.Db, ai.Object, FeatureFlags.MarketingContentStudio)
            : MarketingContentStudioTests.Studio(seed.Db, ai.Object);
        var found = new LocalEvent("Lucca Comics & Games", new DateOnly(2026, 10, 1), WikiUrl, "Festival del fumetto a fine ottobre.",
            recurring ? MarketingStudio.RecurringConfidence : "confirmed");

        await studio.GenerateAsync(new HostScope(seed.OrgId),
            new StudioBrief(seed.Property.Id, seed.Segment.Id, "email", "Invita gli ospiti al festival", found.Name, found), CancellationToken.None);

        Assert.Equal(recurring, sent!.SystemPrompt!.Contains("only indicative", StringComparison.Ordinal));
        Assert.Equal(recurring, sent.SystemPrompt.Contains("Never write its day or its full date", StringComparison.Ordinal));
        if (recurring) Assert.DoesNotContain("2026-10-01", sent.Prompt);
        else Assert.Contains("2026-10-01", sent.Prompt);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Generate_WithAGroup_GivesTheAiItsNameAndItsRulesInWords(bool contentStudio, bool checkInSoftOptIn)
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        var otherHome = Guid.NewGuid();
        seed.Segment.ConditionJson = System.Text.Json.JsonSerializer.Serialize(new Condition
        {
            Groups =
            [
                new ConditionGroup { Operator = "OR", Rules = [new ConditionRule { FieldId = "stage", Operator = "in", Value = new[] { "loyal" } },
                    new ConditionRule { FieldId = "totalStays", Operator = "greaterThan", Value = 2 }] },
                new ConditionGroup { Rules = [new ConditionRule { FieldId = "propertyHistory", Operator = "in", Value = new[] { otherHome.ToString() } }] },
            ],
        });
        await seed.Db.SaveChangesAsync();
        AiRequest? sent = null;
        var ai = new Mock<IAiProvider>();
        ai.Setup(s => s.GenerateAsync(It.IsAny<AiRequest>(), It.IsAny<AiModelTier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AiRequest, AiModelTier, string, CancellationToken>((request, _, _, _) => sent = request)
            .ReturnsAsync(new AiGenerationResult(EmailCopy, 1, 1, AiModelTier.Standard, false));
        string[] flags =
        [
            .. contentStudio ? new[] { FeatureFlags.MarketingContentStudio } : [],
            .. checkInSoftOptIn ? new[] { FeatureFlags.CheckInSoftOptIn } : [],
        ];
        var studio = MarketingContentStudioTests.Studio(seed.Db, ai.Object, flags);

        await studio.GenerateAsync(new HostScope(seed.OrgId), new StudioBrief(seed.Property.Id, seed.Segment.Id, "facebook", "Autunno in villa"), CancellationToken.None);

        using var prompt = System.Text.Json.JsonDocument.Parse(sent!.Prompt);
        var group = prompt.RootElement.GetProperty("guestGroup");
        Assert.Equal(seed.Segment.Name, group.GetProperty("group").GetString());
        Assert.Equal("loyalty stage: one of loyal or number of stays: more than 2; and stayed at some of the host's homes",
            group.GetProperty("rules").GetString());
        Assert.DoesNotContain(otherHome.ToString(), sent.Prompt);
        Assert.Contains("guestGroup is the group of past guests", sent.SystemPrompt);
        if (checkInSoftOptIn)
            Assert.Contains("never products or services of third parties", sent.SystemPrompt);
        else
            Assert.DoesNotContain("never products or services of third parties", sent.SystemPrompt);
    }

    [Theory]
    [InlineData("[\"music\"]", "alreadyKnown", new string[0])]
    [InlineData("[\"music\",\"nature\"]", "suggested", new[] { "nature" })]
    [InlineData("[]", "noneJustified", new string[0])]
    public async Task InterestSuggestion_SaysWhenTheAiOnlyFoundInterestsTheGuestAlreadyHas(string answer, string outcome, string[] suggested)
    {
        await using var db = new AppDbContext(CrmTestWorld.NewStore());
        var org = Guid.NewGuid();
        var profile = new GuestCrmProfile
        {
            OrgId = org,
            CompositeKeyHash = "anna",
            MarketingCategoryOverridesJson = System.Text.Json.JsonSerializer.Serialize(new MarketingCategoryChoices { Interests = ["music"] }),
        };
        db.GuestCrmProfiles.Add(profile);
        var guest = CrmTestWorld.AddGuest(db, org, "Anna", "Rossi", "anna@example.com");
        guest.GuestCrmProfileId = profile.Id;
        CrmTestWorld.AddBooking(db, guest, Guid.NewGuid(), BookingStatus.Confirmed, BookingSource.Direct, -40, 3, 300m).SpecialRequests =
            "Veniamo per i concerti in piazza e una passeggiata nella natura";
        await db.SaveChangesAsync();
        var profiles = new Mock<ICrmProfileReadService>();
        profiles.Setup(p => p.BookingsInScope(It.IsAny<HostScope>())).Returns(db.Bookings);
        profiles.Setup(p => p.ProfilesInScope(It.IsAny<HostScope>())).Returns(db.GuestCrmProfiles);
        var config = new ConfigurationBuilder().Build();
        var service = new MarketingGuestCategoryService(db, profiles.Object, MarketingContentStudioTests.Ai(answer).Object,
            new MarketingContentStudioTests.Flags(FeatureFlags.MarketingGuestInterestAi), new MarketingAiQuota(db, config, TimeProvider.System), TimeProvider.System);

        var result = await service.SuggestAsync(new HostScope(org), profile.Id, CancellationToken.None);

        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(suggested, result.SuggestedInterests);
    }

    private static MarketingStudio Studio(MarketingContentStudioTests.Seed seed, IAiProvider ai, IPublicPlaceResearch places,
        IWebSearchClient? web = null, HttpMessageHandler? openData = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var campaigns = Casazen.Tests.Unit.Services.CampaignServiceTests.NewService(seed.Db, Mock.Of<IEmailService>(),
            Casazen.Tests.Unit.Services.CampaignServiceTests.Links());
        var openEvents = new MarketingOpenEvents(new HttpClient(openData ?? new NotFound()) { BaseAddress = new Uri("https://opendata.example.org/") },
            NullLogger<MarketingOpenEvents>.Instance);
        return new MarketingStudio(seed.Db, ai, web ?? Mock.Of<IWebSearchClient>(), null!, new MarketingAiQuota(seed.Db, config, TimeProvider.System), config, campaigns,
            TimeProvider.System, openEvents, new MarketingContentStudioTests.Flags(FeatureFlags.MarketingContentStudio), places);
    }

    private static EventRequest Autumn(MarketingContentStudioTests.Seed seed) => new(seed.Property.Id, new DateOnly(2026, 10, 1), new DateOnly(2026, 11, 30));

    private static Mock<IPublicPlaceResearch> TownPage()
    {
        var places = new Mock<IPublicPlaceResearch>();
        places.Setup(p => p.FindEventsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PlaceSource("Lucca", WikiUrl, "Lucca Comics & Games: festival del fumetto a fine ottobre; Luminara di Santa Croce: processione del 13 settembre")]);
        return places;
    }

    private static async Task<MarketingContentStudioTests.Seed> SeedInSouthTyrolAsync()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        seed.Property.Latitude = 46.5m;
        seed.Property.Longitude = 11.35m;
        await seed.Db.SaveChangesAsync();
        return seed;
    }

    private sealed class NotFound : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class OfficialEvents : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"Items":[{"Self":"https://tourism.api.opendatahub.com/v1/Event/123","Detail":{"it":{"Title":"Törggelen"}},
                    "LicenseInfo":{"License":"CC0","Author":"Comune"},"EventDate":[{"From":"2026-10-15T10:00:00"}]}]}
                    """),
            });
    }

    private sealed class TimesOut : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout", new TimeoutException());
    }
}
