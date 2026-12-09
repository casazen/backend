using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.External.Meta;
using Casazen.Infrastructure.Services;
using Casazen.Web.HealthChecks;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class MetaSocialTests
{
    private const string Secret = "unit-test-app-secret";
    private const string PageToken = "page-token";
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private static MetaSocialOptions Options() => new()
    {
        AppId = "4242",
        AppSecret = Secret,
        ConfigId = "cfg-1",
        ApiVersion = "v27.0",
        RedirectUri = "https://app.example.org" + MetaSocialOptions.CallbackPath,
    };

    private sealed record Call(HttpMethod Method, string Path, Dictionary<string, string> Query, Dictionary<string, string> Form, string? Bearer);

    private sealed class Graph(Func<Call, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Call> Calls { get; } = [];

        public int Count(HttpMethod method, string path) => Calls.Count(c => c.Method == method && c.Path == path);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query).ToDictionary(p => p.Key, p => p.Value.ToString());
            var form = request.Content is null ? []
                : QueryHelpers.ParseQuery(await request.Content.ReadAsStringAsync(cancellationToken)).ToDictionary(p => p.Key, p => p.Value.ToString());
            var call = new Call(request.Method, path[(path.IndexOf('/') + 1)..], query, form, request.Headers.Authorization?.Parameter);
            Calls.Add(call);
            return answer(call);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static MetaGraphClient Client(Graph graph) =>
        new(new HttpClient(graph), Microsoft.Extensions.Options.Options.Create(Options()), NullLogger<MetaGraphClient>.Instance);

    private static MetaSocialPublisher Publisher(Graph graph, DateTimeOffset? now = null) =>
        new(Client(graph), Microsoft.Extensions.Options.Options.Create(Options()), new FixedTimeProvider(now ?? Now), NullLogger<MetaSocialPublisher>.Instance)
        {
            PollDelays = [],
        };

    private sealed class Progress : ISocialPublishProgress
    {
        public Dictionary<string, string?> States { get; } = [];

        public string? Get(string platform) => States.GetValueOrDefault(platform);

        public Task SaveAsync(string platform, string? stateJson, CancellationToken cancellationToken)
        {
            States[platform] = stateJson;
            return Task.CompletedTask;
        }
    }

    private static readonly SocialCredential Credential = new(PageToken, "501", "1784");

    private static SocialPublishRequest Request(string caption, IReadOnlyList<string> platforms, IReadOnlyList<string> media, string? link = null) =>
        new(caption, platforms, media, "post-key", link);

    [Fact]
    public async Task GraphClient_SignsEveryTokenCallWithTheProof_AndTheOAuthExchangesUseTheClientSecretOnly()
    {
        var graph = new Graph(_ => Json("""{"id":"1"}"""));
        var client = Client(graph);

        await client.GetAsync("{page}", "501", new Dictionary<string, string?> { ["fields"] = "id" }, PageToken, default);
        await client.ExchangeCodeAsync("the-code", default);

        var signed = graph.Calls[0];
        Assert.Equal("501", signed.Path);
        Assert.Equal(PageToken, signed.Bearer);
        Assert.Equal(Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes(PageToken))),
            signed.Query["appsecret_proof"]);
        Assert.False(signed.Query.ContainsKey("access_token"));
        var exchange = graph.Calls[1];
        Assert.Null(exchange.Bearer);
        Assert.False(exchange.Query.ContainsKey("appsecret_proof"));
        Assert.Equal("the-code", exchange.Query["code"]);
        Assert.Equal(Options().RedirectUri, exchange.Query["redirect_uri"]);
    }

    [Fact]
    public async Task GraphClient_ReadsTheErrorCodesButNeverTheMessage_AndTellsAnUnknownOutcomeApart()
    {
        var graph = new Graph(call => call.Path switch
        {
            "error" => Json("""{"error":{"message":"Il testo del post","type":"OAuthException","code":190,"error_subcode":460,"fbtrace_id":"Tr4ce"}}""",
                HttpStatusCode.BadRequest),
            "html" => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>") },
            _ => throw new HttpRequestException("down"),
        });
        var client = Client(graph);

        var error = await client.GetAsync("x", "error", new Dictionary<string, string?>(), PageToken, default);
        Assert.Equal(MetaCallKind.GraphError, error.Kind);
        Assert.Equal(new MetaGraphError(190, 460, "OAuthException", "Tr4ce"), error.Error);
        Assert.Equal(MetaCallKind.Unknown, (await client.GetAsync("x", "html", new Dictionary<string, string?>(), PageToken, default)).Kind);
        Assert.Equal(MetaCallKind.Unknown, (await client.GetAsync("x", "down", new Dictionary<string, string?>(), PageToken, default)).Kind);
    }

    [Fact]
    public async Task GraphClient_ReadsTheWaitOfTheUsageHeaders()
    {
        var graph = new Graph(_ =>
        {
            var response = Json("""{"error":{"code":32,"type":"OAuthException"}}""", HttpStatusCode.BadRequest);
            response.Headers.Add("X-Business-Use-Case-Usage", """{"501":[{"type":"pages","call_count":100,"estimated_time_to_regain_access":17}]}""");
            return response;
        });

        var response = await Client(graph).GetAsync("x", "501/feed", new Dictionary<string, string?>(), PageToken, default);

        Assert.Equal(TimeSpan.FromMinutes(17), response.RegainAccessIn);
        Assert.Equal(MetaErrorAction.RateLimited, MetaErrorMap.Of(response.Error).Action);
    }

    [Theory]
    [InlineData(190, null, "meta_token_invalid", MetaErrorAction.Reconnect)]
    [InlineData(190, 492, "meta_permission", MetaErrorAction.Reconnect)]
    [InlineData(102, null, "meta_token_invalid", MetaErrorAction.Reconnect)]
    [InlineData(10, null, "meta_permission", MetaErrorAction.Reconnect)]
    [InlineData(200, null, "meta_permission", MetaErrorAction.Reconnect)]
    [InlineData(230, null, "meta_permission", MetaErrorAction.Reconnect)]
    [InlineData(4, null, "meta_rate_limited", MetaErrorAction.RateLimited)]
    [InlineData(32, null, "meta_rate_limited", MetaErrorAction.RateLimited)]
    [InlineData(9, 2207042, "meta_daily_limit", MetaErrorAction.Failed)]
    [InlineData(9007, 2207027, "meta_not_ready", MetaErrorAction.NotReady)]
    [InlineData(24, 2207008, "meta_container_expired", MetaErrorAction.ContainerExpired)]
    [InlineData(36003, null, "meta_media_ratio", MetaErrorAction.Failed)]
    [InlineData(368, null, "meta_policy_blocked", MetaErrorAction.Failed)]
    [InlineData(506, null, "meta_duplicate", MetaErrorAction.Duplicate)]
    [InlineData(2, null, "meta_temporary", MetaErrorAction.Temporary)]
    [InlineData(100, null, "meta_rejected", MetaErrorAction.Failed)]
    public void ErrorMap_TurnsGraphCodesIntoShortCodesAndActions(int code, int? subcode, string expected, MetaErrorAction action)
    {
        Assert.Equal(new MetaErrorOutcome(expected, action), MetaErrorMap.Of(new MetaGraphError(code, subcode, null, null)));
    }

    private static string Signed(string payloadJson, string secret)
    {
        var payload = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        return WebEncoders.Base64UrlEncode(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes(payload))) + "." + payload;
    }

    [Fact]
    public void SignedRequest_GivesTheUserOnlyForAValidSignatureOfTheApp()
    {
        var issued = Now.ToUnixTimeSeconds();
        var valid = $$"""{"algorithm":"HMAC-SHA256","issued_at":{{issued}},"user_id":"1234567"}""";

        Assert.Equal("1234567", MetaSignedRequest.UserIdOf(Signed(valid, Secret), Secret, Now.UtcDateTime));
        Assert.Null(MetaSignedRequest.UserIdOf(Signed(valid, "another"), Secret, Now.UtcDateTime));
        Assert.Null(MetaSignedRequest.UserIdOf(Signed(valid.Replace("HMAC-SHA256", "none"), Secret), Secret, Now.UtcDateTime));
        Assert.Null(MetaSignedRequest.UserIdOf(Signed(valid.Replace("1234567", "12a"), Secret), Secret, Now.UtcDateTime));
        Assert.Null(MetaSignedRequest.UserIdOf(Signed(valid.Replace(issued.ToString(), (issued + 3600).ToString()), Secret), Secret, Now.UtcDateTime));
        Assert.Null(MetaSignedRequest.UserIdOf("not-signed", Secret, Now.UtcDateTime));
        Assert.Null(MetaSignedRequest.UserIdOf(Signed(valid, Secret), "", Now.UtcDateTime));
    }

    [Fact]
    public async Task Facebook_ALinkPostGoesToTheFeed_ATextOfOnePhotoIsItsCaption_SeveralPhotosAreAttached()
    {
        var id = 0;
        var graph = new Graph(call => call.Path switch
        {
            "501/photos" when call.Form.GetValueOrDefault("published") == "false" => Json($$"""{"id":"photo-{{++id}}"}"""),
            "501/photos" => Json("""{"id":"p","post_id":"501_9"}"""),
            "501/feed" => Json("""{"id":"501_7"}"""),
            _ => Json("""{"permalink_url":"https://www.facebook.com/villa/posts/7"}"""),
        });
        var publisher = Publisher(graph);

        var text = await publisher.PublishAsync(Credential, Request("Ciao", ["facebook"], [], "https://villa.example.org/?utm_source=facebook"), new Progress());
        var feed = graph.Calls.Single(c => c.Path == "501/feed");
        Assert.Equal("https://villa.example.org/?utm_source=facebook", feed.Form["link"]);
        Assert.Equal("Ciao", feed.Form["message"]);
        Assert.Equal("https://www.facebook.com/villa/posts/7", Assert.Single(text.Platforms).PostUrl);
        Assert.Empty(text.Pending);

        await publisher.PublishAsync(Credential, Request("Una foto", ["facebook"], ["https://cdn.example.org/1.jpg"]), new Progress());
        var photo = graph.Calls.Single(c => c.Path == "501/photos");
        Assert.Equal("Una foto", photo.Form["caption"]);
        Assert.Equal("true", photo.Form["published"]);

        graph.Calls.Clear();
        var album = await publisher.PublishAsync(Credential,
            Request("Tre foto", ["facebook"], ["https://cdn.example.org/1.jpg", "https://cdn.example.org/2.jpg", "https://cdn.example.org/3.jpg"]), new Progress());
        Assert.Equal(3, graph.Count(HttpMethod.Post, "501/photos"));
        var attached = graph.Calls.Single(c => c.Path == "501/feed");
        Assert.Equal("""{"media_fbid":"photo-1"}""", attached.Form["attached_media[0]"]);
        Assert.Equal("""{"media_fbid":"photo-3"}""", attached.Form["attached_media[2]"]);
        Assert.True(Assert.Single(album.Platforms).Success);
        Assert.All(graph.Calls, c => Assert.Equal(PageToken, c.Bearer));
    }

    [Fact]
    public async Task Facebook_AnAnswerLostAfterThePost_IsFoundOnThePage_AndNeverPostedTwice()
    {
        var lost = true;
        var graph = new Graph(call => (call.Method.Method, call.Path) switch
        {
            ("POST", "501/feed") when lost => new HttpResponseMessage(HttpStatusCode.GatewayTimeout) { Content = new StringContent("") },
            ("GET", "501/published_posts") => Json("""{"data":[{"id":"501_42","message":"Ciao","permalink_url":"https://www.facebook.com/villa/posts/42"}]}"""),
            _ => Json("""{"id":"501_43"}"""),
        });
        var progress = new Progress();

        var first = await Publisher(graph).PublishAsync(Credential, Request("Ciao", ["facebook"], []), progress);
        Assert.Equal(["facebook"], first.Pending);
        Assert.Empty(first.Platforms);
        Assert.Contains("publishStartedAt", progress.States["facebook"]);

        lost = false;
        var second = await Publisher(graph, Now.AddMinutes(2)).PublishAsync(Credential, Request("Ciao", ["facebook"], []), progress);
        Assert.Equal(1, graph.Count(HttpMethod.Post, "501/feed"));
        var result = Assert.Single(second.Platforms);
        Assert.Equal("501_42", result.PostId);
        Assert.Equal("https://www.facebook.com/villa/posts/42", result.PostUrl);

        var third = await Publisher(graph, Now.AddMinutes(4)).PublishAsync(Credential, Request("Ciao", ["facebook"], []), progress);
        Assert.Equal(1, graph.Count(HttpMethod.Post, "501/feed"));
        Assert.Equal("501_42", Assert.Single(third.Platforms).PostId);
    }

    [Fact]
    public async Task Instagram_AContainerStillProcessingWaitsWithoutUsingAnAttempt_ThenPublishesOnce()
    {
        var status = "IN_PROGRESS";
        var graph = new Graph(call => (call.Method.Method, call.Path) switch
        {
            ("POST", "1784/media") => Json("""{"id":"c-1"}"""),
            ("GET", "c-1") => Json($$"""{"status_code":"{{status}}"}"""),
            ("GET", "1784/content_publishing_limit") => Json("""{"data":[{"quota_usage":3,"config":{"quota_total":100}}]}"""),
            ("POST", "1784/media_publish") => Json("""{"id":"m-1"}"""),
            ("GET", "m-1") => Json("""{"permalink":"https://www.instagram.com/p/xyz/"}"""),
            _ => Json("""{}""", HttpStatusCode.NotFound),
        });
        var progress = new Progress();

        var waiting = await Publisher(graph).PublishAsync(Credential, Request("Ciao", ["instagram"], ["https://cdn.example.org/1.jpg"]), progress);
        Assert.Equal(["instagram"], waiting.Pending);
        Assert.False(waiting.CountsAsAttempt);
        Assert.Equal(0, graph.Count(HttpMethod.Post, "1784/media_publish"));
        var container = graph.Calls.Single(c => c.Path == "1784/media");
        Assert.Equal("https://cdn.example.org/1.jpg", container.Form["image_url"]);
        Assert.Equal("Ciao", container.Form["caption"]);

        status = "FINISHED";
        var done = await Publisher(graph).PublishAsync(Credential, Request("Ciao", ["instagram"], ["https://cdn.example.org/1.jpg"]), progress);
        Assert.Equal(1, graph.Count(HttpMethod.Post, "1784/media"));
        Assert.Equal(1, graph.Count(HttpMethod.Post, "1784/media_publish"));
        var result = Assert.Single(done.Platforms);
        Assert.Equal(("m-1", "https://www.instagram.com/p/xyz/"), (result.PostId, result.PostUrl));

        await Publisher(graph).PublishAsync(Credential, Request("Ciao", ["instagram"], ["https://cdn.example.org/1.jpg"]), progress);
        Assert.Equal(1, graph.Count(HttpMethod.Post, "1784/media_publish"));
    }

    [Fact]
    public async Task Instagram_SeveralPhotosMakeACarousel_AndTheDailyQuotaStopsBeforePublishing()
    {
        var child = 0;
        var graph = new Graph(call => (call.Method.Method, call.Path) switch
        {
            ("POST", "1784/media") when call.Form.ContainsKey("is_carousel_item") => Json($$"""{"id":"child-{{++child}}"}"""),
            ("POST", "1784/media") => Json("""{"id":"carousel"}"""),
            ("GET", "carousel") => Json("""{"status_code":"FINISHED"}"""),
            ("GET", "1784/content_publishing_limit") => Json("""{"data":[{"quota_usage":100,"config":{"quota_total":100}}]}"""),
            _ => Json("""{"id":"never"}"""),
        });

        var result = await Publisher(graph).PublishAsync(Credential,
            Request("Ciao", ["instagram"], ["https://cdn.example.org/1.jpg", "https://cdn.example.org/2.jpg"]), new Progress());

        var carousel = graph.Calls.Single(c => c.Path == "1784/media" && c.Form.GetValueOrDefault("media_type") == "CAROUSEL");
        Assert.Equal("child-1,child-2", carousel.Form["children"]);
        Assert.Equal("meta_daily_limit", Assert.Single(result.Platforms).Error);
        Assert.Equal(0, graph.Count(HttpMethod.Post, "1784/media_publish"));
    }

    [Fact]
    public async Task ARevokedToken_FailsThePost_AndAsksForANewLogin()
    {
        var graph = new Graph(_ => Json("""{"error":{"code":190,"type":"OAuthException"}}""", HttpStatusCode.BadRequest));

        var result = await Publisher(graph).PublishAsync(Credential, Request("Ciao", ["facebook", "instagram"], ["https://cdn.example.org/1.jpg"]), new Progress());

        Assert.True(result.ReconnectRequired);
        Assert.Empty(result.Pending);
        Assert.All(result.Platforms, p => Assert.Equal("meta_token_invalid", p.Error));
        var accounts = await Assert.ThrowsAsync<SocialReconnectRequiredException>(() => Publisher(graph).AccountsAsync(Credential));
        Assert.Equal("meta_token_invalid", accounts.Code);
    }

    [Fact]
    public void Accounts_NameThePageAndItsInstagramAccount_AndKeepTheInstagramIdOutOfTheJson()
    {
        using var page = JsonDocument.Parse("""
            {"id":"501","name":"Villa Aurora","link":"https://www.facebook.com/villa","instagram_business_account":{"id":"1784","username":"villa.aurora"}}
            """);

        var accounts = MetaSocialPublisher.AccountsOf(page.RootElement);

        Assert.Equal(["facebook", "instagram"], accounts.Select(a => a.Platform));
        Assert.Equal("https://www.instagram.com/villa.aurora/", accounts[1].ProfileUrl);
        Assert.Equal("1784", accounts[1].ExternalId);
        Assert.DoesNotContain("1784", JsonSerializer.Serialize(accounts));
    }

    [Fact]
    public void Options_NameTheMissingVariablesNeverTheirValues()
    {
        Assert.Empty(Options().Problems());
        Assert.True(Options().IsConfigured);

        var broken = new MetaSocialOptions { AppId = "abc", AppSecret = "", ConfigId = "", Scopes = "", ApiVersion = "27", RedirectUri = "http://x/y" };
        Assert.Equal(["Social__Meta__AppId", "Social__Meta__AppSecret", "Social__Meta__ConfigId", "Social__Meta__ApiVersion", "Social__Meta__RedirectUri"],
            broken.Problems());

        Assert.True(MetaSocialOptions.IsRedirectUri("https://casazen.example" + MetaSocialOptions.CallbackPath));
        Assert.False(MetaSocialOptions.IsRedirectUri("https://casazen.example" + MetaSocialOptions.CallbackPath + "?x=1"));
        Assert.False(MetaSocialOptions.IsRedirectUri("https://casazen.example/app/other"));
        Assert.True(MetaSocialOptions.IsApiVersion("v27.0"));
        Assert.False(MetaSocialOptions.IsApiVersion("latest"));
    }

    private static async Task<HealthCheckResult> HealthAsync(bool flag, SocialOptions social, MetaSocialOptions meta)
    {
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.MarketingSocialPublishing)).Returns(flag);
        var check = new SocialPublishingConfigurationHealthCheck(flags.Object, Microsoft.Extensions.Options.Options.Create(social),
            Microsoft.Extensions.Options.Options.Create(meta), Microsoft.Extensions.Options.Options.Create(new SocialPublishingOptions()));
        return await check.CheckHealthAsync(new HealthCheckContext());
    }

    [Fact]
    public async Task HealthCheck_IsDegradedOnlyAndNeverPrintsTheSecret()
    {
        Assert.Equal(HealthStatus.Healthy, (await HealthAsync(false, new SocialOptions(), new MetaSocialOptions())).Status);
        Assert.Equal(HealthStatus.Healthy, (await HealthAsync(true, new SocialOptions(), Options())).Status);

        var secretOnly = new MetaSocialOptions { AppSecret = "do-not-print-me" };
        var degraded = await HealthAsync(true, new SocialOptions(), secretOnly);
        Assert.Equal(HealthStatus.Degraded, degraded.Status);
        Assert.Contains("Social__Meta__AppId", degraded.Description);
        Assert.DoesNotContain("do-not-print-me", degraded.Description);
        Assert.Equal(HealthStatus.Degraded, (await HealthAsync(true, new SocialOptions { Provider = "other" }, Options())).Status);
        Assert.Equal(HealthStatus.Degraded, (await HealthAsync(true, new SocialOptions { Provider = "ayrshare" }, Options())).Status);
    }

    private sealed class Named(string name, bool configured) : ISocialPublisher
    {
        public string Name => name;
        public bool IsConfigured => configured;
        public IReadOnlyList<string> Platforms => [];

        public Task<IReadOnlyList<SocialAccount>> AccountsAsync(SocialCredential credential, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<SocialPublishResult> PublishAsync(SocialCredential credential, SocialPublishRequest request, ISocialPublishProgress progress,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public void Publishers_TheProviderSettingPicksNewConnections_AndOnlyAConfiguredOneIsUsed()
    {
        var all = new ISocialPublisher[] { new Named("meta", true), new Named("ayrshare", false) };

        Assert.Equal("meta", new SocialPublishers(all, Microsoft.Extensions.Options.Options.Create(new SocialOptions())).Default?.Name);
        Assert.Null(new SocialPublishers(all, Microsoft.Extensions.Options.Options.Create(new SocialOptions { Provider = "ayrshare" })).Default);
        Assert.Null(new SocialPublishers(all, Microsoft.Extensions.Options.Options.Create(new SocialOptions())).For("ayrshare"));
        Assert.Equal("meta", new SocialPublishers(all, Microsoft.Extensions.Options.Options.Create(new SocialOptions { Provider = " Meta " })).Default?.Name);
    }

    [Fact]
    public void Subprocessors_ListMetaOnlyWhenPublishingIsOnAndTheAppIsConfigured()
    {
        static IConfiguration Settings(bool flag, bool configured) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:MarketingSocialPublishing"] = flag ? "true" : "false",
            ["Social:Meta:AppId"] = configured ? "4242" : "",
            ["Social:Meta:AppSecret"] = configured ? Secret : "",
            ["Social:Meta:ConfigId"] = "cfg",
            ["Social:Meta:RedirectUri"] = "https://app.example.org" + MetaSocialOptions.CallbackPath,
        }).Build();

        var meta = Assert.Single(LegalSubprocessorCatalog.Build(Settings(true, true)), i => i.Key == LegalSubprocessorCatalog.Meta);
        Assert.Equal("socialPublishing", meta.PurposeKey);
        Assert.DoesNotContain(LegalSubprocessorCatalog.Build(Settings(false, true)), i => i.Key == LegalSubprocessorCatalog.Meta);
        Assert.DoesNotContain(LegalSubprocessorCatalog.Build(Settings(true, false)), i => i.Key == LegalSubprocessorCatalog.Meta);
    }
}
