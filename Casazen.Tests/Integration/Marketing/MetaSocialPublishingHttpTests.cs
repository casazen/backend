using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Meta;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Services;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

// Meta's Graph API as the tests need it: one Page with its Instagram account, a token that can be revoked, every call recorded.
public sealed class FakeGraph : HttpMessageHandler
{
    public const string AppId = "1234567890";
    public const string AppSecret = "test-only-app-secret";
    public const string PageId = "501";
    public const string SecondPageId = "502";
    public const string InstagramId = "1784";
    public const string PageToken = "page-token-501";

    public ConcurrentQueue<(HttpMethod Method, string Path, Dictionary<string, string> Query, Dictionary<string, string> Form, string? Bearer)> Calls { get; } = new();
    public string MetaUserId { get; set; } = "9001";
    public bool Revoked { get; set; }
    public bool TwoPages { get; set; }
    private int _posts;

    public int Count(HttpMethod method, string path) => Calls.Count(c => c.Method == method && c.Path == path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var path = uri.AbsolutePath.TrimStart('/');
        path = path[(path.IndexOf('/') + 1)..];
        var query = QueryHelpers.ParseQuery(uri.Query).ToDictionary(p => p.Key, p => p.Value.ToString());
        var form = request.Content is null ? new Dictionary<string, string>()
            : QueryHelpers.ParseQuery(await request.Content.ReadAsStringAsync(cancellationToken)).ToDictionary(p => p.Key, p => p.Value.ToString());
        var bearer = request.Headers.Authorization?.Parameter;
        Calls.Enqueue((request.Method, path, query, form, bearer));
        return Answer(request.Method, path, query, bearer);
    }

    private HttpResponseMessage Answer(HttpMethod method, string path, Dictionary<string, string> query, string? bearer)
    {
        if (Revoked && bearer == PageToken)
            return Json(HttpStatusCode.BadRequest, """{"error":{"message":"Error validating access token","type":"OAuthException","code":190,"fbtrace_id":"T1"}}""");
        if (bearer is not null && query.GetValueOrDefault("appsecret_proof") != MetaGraphClient.Proof(AppSecret, bearer))
            return Json(HttpStatusCode.BadRequest, """{"error":{"type":"GraphMethodException","code":100}}""");

        return (method.Method, path) switch
        {
            ("GET", "oauth/access_token") when query.ContainsKey("code") => Json("""{"access_token":"short-user","token_type":"bearer","expires_in":3600}"""),
            ("GET", "oauth/access_token") => Json("""{"access_token":"long-user","token_type":"bearer","expires_in":5184000}"""),
            ("GET", "debug_token") when query["input_token"] == PageToken && Revoked =>
                Json($$$"""{"data":{"error":{"code":190,"subcode":460},"is_valid":false,"app_id":"{{{AppId}}}","type":"PAGE"}}"""),
            ("GET", "debug_token") when query["input_token"] == PageToken =>
                Json($$$"""{"data":{"is_valid":true,"app_id":"{{{AppId}}}","type":"PAGE","profile_id":"{{{PageId}}}","expires_at":0}}"""),
            ("GET", "debug_token") => Json($$$"""
                {"data":{"is_valid":true,"app_id":"{{{AppId}}}","type":"USER","user_id":"{{{MetaUserId}}}",
                 "scopes":["pages_show_list","pages_read_engagement","pages_manage_posts","instagram_basic","instagram_content_publish"]}}
                """),
            ("GET", "me") => Json($$$"""{"id":"{{{MetaUserId}}}"}"""),
            ("GET", "me/accounts") => Json(TwoPages
                ? $$$"""
                  {"data":[{"id":"{{{SecondPageId}}}","name":"Agriturismo","tasks":["CREATE_CONTENT"]},
                   {"id":"{{{PageId}}}","name":"Villa Aurora","tasks":["MANAGE","CREATE_CONTENT"],"instagram_business_account":{"id":"{{{InstagramId}}}","username":"villa.aurora"}},
                   {"id":"503","name":"Solo analisi","tasks":["ANALYZE"]}]}
                  """
                : $$$"""
                  {"data":[{"id":"{{{PageId}}}","name":"Villa Aurora","link":"https://www.facebook.com/villa.aurora","tasks":["CREATE_CONTENT"],
                   "instagram_business_account":{"id":"{{{InstagramId}}}","username":"villa.aurora"}}]}
                  """),
            ("GET", PageId) => Json($$$"""
                {"id":"{{{PageId}}}","name":"Villa Aurora","link":"https://www.facebook.com/villa.aurora","access_token":"{{{PageToken}}}",
                 "instagram_business_account":{"id":"{{{InstagramId}}}","username":"villa.aurora","name":"Villa Aurora"}}
                """),
            ("POST", $"{PageId}/photos") or ("POST", $"{PageId}/feed") => Json($$$"""{"id":"{{{PageId}}}_{{{Interlocked.Increment(ref _posts)}}}","post_id":"{{{PageId}}}_{{{_posts}}}"}"""),
            ("POST", $"{InstagramId}/media") => Json("""{"id":"container-1"}"""),
            ("GET", "container-1") => Json("""{"status_code":"FINISHED","id":"container-1"}"""),
            ("GET", $"{InstagramId}/content_publishing_limit") => Json("""{"data":[{"quota_usage":1,"config":{"quota_total":100}}]}"""),
            ("POST", $"{InstagramId}/media_publish") => Json("""{"id":"media-1"}"""),
            ("GET", "media-1") => Json("""{"permalink":"https://www.instagram.com/p/abc/"}"""),
            ("GET", _) when path.StartsWith(PageId + "_", StringComparison.Ordinal) =>
                Json($$$"""{"permalink_url":"https://www.facebook.com/{{{path}}}"}"""),
            ("DELETE", _) when path == $"{MetaUserId}/permissions" => Json("""{"success":true}"""),
            _ => Json(HttpStatusCode.NotFound, """{"error":{"type":"GraphMethodException","code":803}}"""),
        };
    }

    private static HttpResponseMessage Json(string json) => Json(HttpStatusCode.OK, json);

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

public sealed class MetaSocialFactory : CasazenWebApplicationFactory
{
    public const string RedirectUri = "https://app.example.org/app/short-rent/crm/social/meta-callback";
    public FakeGraph Graph { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:CrmMarketing"] = "true",
            ["Features:MarketingContentStudio"] = "true",
            ["Features:MarketingSocialPublishing"] = "true",
            ["Social:Provider"] = "meta",
            ["Social:Meta:AppId"] = FakeGraph.AppId,
            ["Social:Meta:AppSecret"] = FakeGraph.AppSecret,
            ["Social:Meta:ConfigId"] = "778899",
            ["Social:Meta:ApiVersion"] = "v27.0",
            ["Social:Meta:RedirectUri"] = RedirectUri,
        }));
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(MetaGraphClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Graph);
            services.AddSingleton<MetaSocialPublisher>(sp =>
            {
                var publisher = ActivatorUtilities.CreateInstance<MetaSocialPublisher>(sp);
                publisher.PollDelays = [];
                return publisher;
            });
        });
    }
}

public class MetaSocialPublishingHttpTests(MetaSocialFactory factory) : IClassFixture<MetaSocialFactory>
{
    private const string ReturnPath = "/app/short-rent/crm/campaigns?studio=1";

    private async Task<(string Owner, Guid Org, HttpClient Client)> OwnerAsync()
    {
        factory.Graph.Calls.Clear();
        factory.Graph.MetaUserId = RandomNumberGenerator.GetInt32(100_000, int.MaxValue).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        return (owner, org, factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner"));
    }

    private async Task<MarketingAsset> AssetAsync(Guid org, string owner, string channel = "instagram")
    {
        var property = await factory.SeedPropertyAsync(owner);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var asset = new MarketingAsset
        {
            OrgId = org,
            PropertyId = property.Id,
            SegmentId = Guid.NewGuid(),
            Channel = channel,
            Subject = "Autunno",
            Body = "Vendemmia in villa",
            ContentJson = """{"headline":"Ottobre","body":"Vendemmia in villa","hashtags":["Lucca"],"mediaUrls":["https://cdn.example.org/villa/1.jpg"]}""",
            Revision = 1,
        };
        db.MarketingAssets.Add(asset);
        await db.SaveChangesAsync();
        return asset;
    }

    private static Task<HttpResponseMessage> PublishAsync(HttpClient client, Guid asset, params string[] platforms) =>
        client.PostAsJsonAsync($"/api/campaigns/social/assets/{asset}/publish", new { platforms, returnPath = ReturnPath });

    private async Task<SocialRunOutcome> RunJobAsync(Guid org, Guid postId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(org);
        return await scope.ServiceProvider.GetRequiredService<MarketingSocialService>().RunAsync(postId, default);
    }

    private async Task<T> InDbAsync<T>(Func<AppDbContext, Task<T>> read)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static string StateOf(string authorizeUrl) => QueryHelpers.ParseQuery(new Uri(authorizeUrl).Query)["state"].ToString();

    private async Task<string> ConnectRequiredAsync(HttpClient client, Guid asset, params string[] platforms)
    {
        var response = await PublishAsync(client, asset, platforms);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("connect_required", body.GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("post").ValueKind);
        return body.GetProperty("authorizeUrl").GetString()!;
    }

    [Fact]
    public async Task FirstClick_LoginResumesThePublication_LaterClicksPublishDirectly_RevokedTokenAsksForTheLoginAgain()
    {
        var (owner, org, client) = await OwnerAsync();
        var first = await AssetAsync(org, owner);

        var authorize = await ConnectRequiredAsync(client, first.Id, "instagram", "facebook");
        var url = new Uri(authorize);
        var query = QueryHelpers.ParseQuery(url.Query);
        Assert.Equal("https://www.facebook.com/v27.0/dialog/oauth", url.GetLeftPart(UriPartial.Path));
        Assert.Equal("778899", query["config_id"].ToString());
        Assert.False(query.ContainsKey("scope"));
        Assert.Equal("reauthenticate", query["auth_type"].ToString());
        Assert.Equal(FakeGraph.AppId, query["client_id"].ToString());
        Assert.Equal(MetaSocialFactory.RedirectUri, query["redirect_uri"].ToString());
        Assert.Equal("code", query["response_type"].ToString());
        Assert.Empty(await InDbAsync(db => db.MarketingSocialPosts.Where(p => p.AssetId == first.Id).ToListAsync()));

        var complete = await client.PostAsJsonAsync("/api/campaigns/social/meta/complete", new { code = "auth-code", state = StateOf(authorize) });
        complete.EnsureSuccessStatusCode();
        var link = await complete.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("done", link.GetProperty("state").GetString());
        Assert.Equal(ReturnPath, link.GetProperty("returnPath").GetString());
        Assert.True(link.GetProperty("status").GetProperty("connected").GetBoolean());
        Assert.Equal("publishing", link.GetProperty("publish").GetProperty("outcome").GetString());
        var postId = link.GetProperty("publish").GetProperty("post").GetProperty("id").GetGuid();
        Assert.DoesNotContain(FakeGraph.PageToken, await complete.Content.ReadAsStringAsync());
        Assert.DoesNotContain("long-user", await complete.Content.ReadAsStringAsync());

        var connection = await InDbAsync(db => db.MarketingSocialConnections.AsNoTracking().SingleAsync(c => c.OrgId == org));
        Assert.Equal("meta", connection.Provider);
        Assert.Equal(FakeGraph.PageToken, connection.ProfileKey);
        Assert.Equal(FakeGraph.PageId, connection.ProviderRef);
        Assert.Equal(FakeGraph.InstagramId, connection.InstagramAccountId);
        Assert.Equal(factory.Graph.MetaUserId, connection.ExternalUserId);
        var stored = await InDbAsync(db => db.Database
            .SqlQueryRaw<string>("SELECT \"ProfileKey\" AS \"Value\" FROM \"MarketingSocialConnections\" WHERE \"OrgId\" = {0}", org).SingleAsync());
        Assert.NotEqual(FakeGraph.PageToken, stored);
        Assert.DoesNotContain(FakeGraph.PageToken, stored);
        Assert.Null(await InDbAsync(db => db.MarketingSocialLinkSessions.Where(s => s.OrgId == org).Select(s => s.UserToken).SingleAsync()));

        var exchange = Assert.Single(factory.Graph.Calls, c => c.Path == "oauth/access_token" && c.Query.ContainsKey("code"));
        Assert.Equal(MetaSocialFactory.RedirectUri, exchange.Query["redirect_uri"]);
        Assert.Contains(factory.Graph.Calls, c => c.Path == "oauth/access_token" && c.Query.GetValueOrDefault("grant_type") == "fb_exchange_token");
        Assert.All(factory.Graph.Calls.Where(c => c.Bearer is not null), c => Assert.Equal(MetaGraphClient.Proof(FakeGraph.AppSecret, c.Bearer!), c.Query["appsecret_proof"]));

        Assert.False((await RunJobAsync(org, postId)).RunAgain);
        var post = await InDbAsync(db => db.MarketingSocialPosts.AsNoTracking().SingleAsync(p => p.Id == postId));
        Assert.Equal(SocialPostStatus.Published, post.Status);
        Assert.Equal("meta", post.Provider);
        Assert.Equal(1, factory.Graph.Count(HttpMethod.Post, $"{FakeGraph.InstagramId}/media_publish"));
        Assert.Equal(1, factory.Graph.Count(HttpMethod.Post, $"{FakeGraph.PageId}/photos"));
        Assert.All(factory.Graph.Calls.Where(c => c.Method == HttpMethod.Post), c => Assert.Equal(FakeGraph.PageToken, c.Bearer));

        var replay = await client.PostAsJsonAsync("/api/campaigns/social/meta/complete", new { code = "auth-code", state = StateOf(authorize) });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, replay.StatusCode);
        var reload = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/social/meta/session");
        Assert.Equal("done", reload.GetProperty("state").GetString());
        Assert.Equal(postId, reload.GetProperty("publish").GetProperty("post").GetProperty("id").GetGuid());
        Assert.Single(await InDbAsync(db => db.MarketingSocialPosts.Where(p => p.AssetId == first.Id).ToListAsync()));

        var oauthCalls = factory.Graph.Calls.Count(c => c.Path.StartsWith("oauth", StringComparison.Ordinal));
        var second = await AssetAsync(org, owner, "facebook");
        var direct = await PublishAsync(client, second.Id, "facebook");
        direct.EnsureSuccessStatusCode();
        var directBody = await direct.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("publishing", directBody.GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, directBody.GetProperty("authorizeUrl").ValueKind);
        Assert.Equal(oauthCalls, factory.Graph.Calls.Count(c => c.Path.StartsWith("oauth", StringComparison.Ordinal)));
        var secondPost = directBody.GetProperty("post").GetProperty("id").GetGuid();

        factory.Graph.Revoked = true;
        try
        {
            Assert.False((await RunJobAsync(org, secondPost)).RunAgain);
            var failed = await InDbAsync(db => db.MarketingSocialPosts.AsNoTracking().SingleAsync(p => p.Id == secondPost));
            Assert.Equal(SocialPostStatus.Failed, failed.Status);
            Assert.Equal("meta_token_invalid", failed.Error);
            var status = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/social");
            Assert.True(status.GetProperty("reconnectRequired").GetBoolean());
            Assert.False(status.GetProperty("connected").GetBoolean());
            Assert.Equal("meta_token_invalid", status.GetProperty("lastError").GetString());

            var third = await AssetAsync(org, owner, "facebook");
            var again = new Uri(await ConnectRequiredAsync(client, third.Id, "facebook"));
            Assert.Equal("rerequest", QueryHelpers.ParseQuery(again.Query)["auth_type"].ToString());
            Assert.Equal("778899", QueryHelpers.ParseQuery(again.Query)["config_id"].ToString());
        }
        finally
        {
            factory.Graph.Revoked = false;
        }
    }

    [Fact]
    public async Task SeveralPages_TheHostPicksOnce_TheChoiceIsSaved_AndThePublicationRunsOnce()
    {
        var (owner, org, client) = await OwnerAsync();
        var asset = await AssetAsync(org, owner, "facebook");
        factory.Graph.TwoPages = true;
        try
        {
            var authorize = await ConnectRequiredAsync(client, asset.Id, "facebook");
            var complete = await client.PostAsJsonAsync("/api/campaigns/social/meta/complete", new { code = "auth-code", state = StateOf(authorize) });
            complete.EnsureSuccessStatusCode();
            var pick = await complete.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("pick", pick.GetProperty("state").GetString());
            var candidates = pick.GetProperty("candidates").EnumerateArray().ToList();
            Assert.Equal([FakeGraph.PageId, FakeGraph.SecondPageId], candidates.Select(c => c.GetProperty("id").GetString()));
            Assert.Equal("villa.aurora", candidates[0].GetProperty("instagramUsername").GetString());
            Assert.DoesNotContain("long-user", await complete.Content.ReadAsStringAsync());
            Assert.Null(await InDbAsync(db => db.MarketingSocialConnections.SingleOrDefaultAsync(c => c.OrgId == org)));

            var reload = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/social/meta/session");
            Assert.Equal("pick", reload.GetProperty("state").GetString());

            Assert.Equal(HttpStatusCode.UnprocessableEntity,
                (await client.PostAsJsonAsync("/api/campaigns/social/meta/select", new { pageId = "503" })).StatusCode);
            var chosen = await client.PostAsJsonAsync("/api/campaigns/social/meta/select", new { pageId = FakeGraph.PageId });
            chosen.EnsureSuccessStatusCode();
            var done = await chosen.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("done", done.GetProperty("state").GetString());
            Assert.Equal("publishing", done.GetProperty("publish").GetProperty("outcome").GetString());

            var twice = await client.PostAsJsonAsync("/api/campaigns/social/meta/select", new { pageId = FakeGraph.PageId });
            twice.EnsureSuccessStatusCode();
            Assert.Equal(done.GetProperty("publish").GetProperty("post").GetProperty("id").GetGuid(),
                (await twice.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("publish").GetProperty("post").GetProperty("id").GetGuid());
            Assert.Single(await InDbAsync(db => db.MarketingSocialPosts.Where(p => p.AssetId == asset.Id).ToListAsync()));
            Assert.Equal(FakeGraph.PageId, (await InDbAsync(db => db.MarketingSocialConnections.AsNoTracking().SingleAsync(c => c.OrgId == org))).ProviderRef);
        }
        finally
        {
            factory.Graph.TwoPages = false;
        }
    }

    [Fact]
    public async Task AStateOfAnotherPersonOrAForgedOne_IsRefused_AndNothingIsConnected()
    {
        var (owner, org, client) = await OwnerAsync();
        var asset = await AssetAsync(org, owner, "facebook");
        var authorize = await ConnectRequiredAsync(client, asset.Id, "facebook");
        var (_, _, stranger) = await OwnerAsync();

        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await stranger.PostAsJsonAsync("/api/campaigns/social/meta/complete", new { code = "auth-code", state = StateOf(authorize) })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await client.PostAsJsonAsync("/api/campaigns/social/meta/complete", new { code = "auth-code", state = "forged" })).StatusCode);
        Assert.Null(await InDbAsync(db => db.MarketingSocialConnections.SingleOrDefaultAsync(c => c.OrgId == org)));
    }

    [Fact]
    public async Task DisconnectDeletesTheTokenAndThePage_RevokesThePermissions_AndTheNextClickAsksForTheLogin()
    {
        var (owner, org, client) = await OwnerAsync();
        var asset = await AssetAsync(org, owner, "facebook");
        var authorize = await ConnectRequiredAsync(client, asset.Id, "facebook");
        (await client.PostAsJsonAsync("/api/campaigns/social/meta/complete", new { code = "auth-code", state = StateOf(authorize) })).EnsureSuccessStatusCode();
        var scheduled = await AssetAsync(org, owner, "facebook");
        (await client.PostAsJsonAsync($"/api/campaigns/social/assets/{scheduled.Id}/publish",
            new { platforms = new[] { "facebook" }, scheduledAt = DateTime.UtcNow.AddDays(2) })).EnsureSuccessStatusCode();
        var status = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/social");
        Assert.Equal(1, status.GetProperty("scheduledPosts").GetInt32());
        Assert.Equal("redirect", status.GetProperty("connectMode").GetString());

        (await client.DeleteAsync("/api/campaigns/social/connection")).EnsureSuccessStatusCode();

        Assert.Null(await InDbAsync(db => db.MarketingSocialConnections.SingleOrDefaultAsync(c => c.OrgId == org)));
        var revoke = Assert.Single(factory.Graph.Calls, c => c.Method == HttpMethod.Delete);
        Assert.Equal($"{FakeGraph.AppId}|{FakeGraph.AppSecret}", revoke.Bearer);
        var after = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/social");
        Assert.False(after.GetProperty("connected").GetBoolean());
        Assert.True(after.GetProperty("configured").GetBoolean());
        var next = await AssetAsync(org, owner, "facebook");
        await ConnectRequiredAsync(client, next.Id, "facebook");
    }

    [Fact]
    public async Task InstagramRefusesAPhotoItCannotTake_BeforeAnyLogin()
    {
        var (owner, org, client) = await OwnerAsync();
        var asset = await AssetAsync(org, owner);
        await InDbAsync(async db =>
        {
            var row = await db.MarketingAssets.SingleAsync(a => a.Id == asset.Id);
            row.ContentJson = """{"headline":"Ottobre","body":"Vendemmia","mediaUrls":["https://cdn.example.org/villa/1.webp"]}""";
            return await db.SaveChangesAsync();
        });

        var connect = await ConnectRequiredAsync(client, asset.Id, "instagram");
        var complete = await client.PostAsJsonAsync("/api/campaigns/social/meta/complete", new { code = "auth-code", state = StateOf(connect) });
        complete.EnsureSuccessStatusCode();
        var link = await complete.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("error", link.GetProperty("publish").GetProperty("outcome").GetString());
        Assert.Equal("marketing_social_instagram_media", link.GetProperty("publish").GetProperty("error").GetString());
        Assert.Empty(await InDbAsync(db => db.MarketingSocialPosts.Where(p => p.AssetId == asset.Id).ToListAsync()));
    }

    private static string Signed(string payloadJson, string secret)
    {
        var payload = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        var signature = WebEncoders.Base64UrlEncode(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes(payload)));
        return $"{signature}.{payload}";
    }

    private static FormUrlEncodedContent Form(string signedRequest) => new([new("signed_request", signedRequest)]);

    [Fact]
    public async Task MetaCallbacks_CheckTheSignature_Deauthorize_AndDeleteTheData_WithAStatusPage()
    {
        using var anonymous = factory.CreateClient();
        var payload = $$"""{"algorithm":"HMAC-SHA256","issued_at":{{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}},"user_id":"{{factory.Graph.MetaUserId}}"}""";

        Assert.Equal(HttpStatusCode.BadRequest,
            (await anonymous.PostAsync("/api/public/meta/deauthorize", Form(Signed(payload, "another-secret")))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await anonymous.PostAsync("/api/public/meta/data-deletion", Form("x.y"))).StatusCode);

        factory.BackgroundJobClientMock.Invocations.Clear();
        (await anonymous.PostAsync("/api/public/meta/deauthorize", Form(Signed(payload, FakeGraph.AppSecret)))).EnsureSuccessStatusCode();
        factory.BackgroundJobClientMock.Verify(j => j.Create(
            It.Is<Job>(job => job.Type == typeof(MetaUserDataDeletionJob) && job.Method.Name == nameof(MetaUserDataDeletionJob.DeauthorizeAsync) &&
                              (string)job.Args[0] == factory.Graph.MetaUserId),
            It.IsAny<EnqueuedState>()), Times.Once);

        var deletion = await anonymous.PostAsync("/api/public/meta/data-deletion", Form(Signed(payload, FakeGraph.AppSecret)));
        deletion.EnsureSuccessStatusCode();
        var answer = await deletion.Content.ReadFromJsonAsync<JsonElement>();
        var code = answer.GetProperty("confirmation_code").GetString()!;
        Assert.Equal(16, code.Length);
        Assert.EndsWith($"/legale/dati-meta?code={code}", answer.GetProperty("url").GetString());

        var received = await anonymous.GetFromJsonAsync<JsonElement>($"/api/public/meta/data-deletion/{code}");
        Assert.Equal("received", received.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync("/api/public/meta/data-deletion/AAAAAAAAAAAAAAAA")).StatusCode);

        var request = await InDbAsync(db => db.MetaDataDeletionRequests.AsNoTracking().SingleAsync(r => r.ConfirmationCode == code));
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<MetaUserDataDeletionJob>().DeleteAsync(request.Id, factory.Graph.MetaUserId, default);
        var completed = await anonymous.GetFromJsonAsync<JsonElement>($"/api/public/meta/data-deletion/{code}");
        Assert.Equal("completed", completed.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Deauthorize_DropsTheToken_AndAsksTheHostToConnectAgain()
    {
        var (owner, org, client) = await OwnerAsync();
        var asset = await AssetAsync(org, owner, "facebook");
        var authorize = await ConnectRequiredAsync(client, asset.Id, "facebook");
        (await client.PostAsJsonAsync("/api/campaigns/social/meta/complete", new { code = "auth-code", state = StateOf(authorize) })).EnsureSuccessStatusCode();

        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<MetaUserDataDeletionJob>().DeauthorizeAsync(factory.Graph.MetaUserId, default);

        var connection = await InDbAsync(db => db.MarketingSocialConnections.AsNoTracking().SingleAsync(c => c.OrgId == org));
        Assert.Equal("", connection.ProfileKey);
        Assert.NotNull(connection.ReconnectRequiredAt);
        var status = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/social");
        Assert.True(status.GetProperty("reconnectRequired").GetBoolean());
        Assert.Equal("meta_deauthorized", status.GetProperty("lastError").GetString());
    }

    [Fact]
    public async Task TheDailyCheckFindsARevokedToken_EvenWhenNobodyPublishes()
    {
        var (owner, org, client) = await OwnerAsync();
        var asset = await AssetAsync(org, owner, "facebook");
        var authorize = await ConnectRequiredAsync(client, asset.Id, "facebook");
        (await client.PostAsJsonAsync("/api/campaigns/social/meta/complete", new { code = "auth-code", state = StateOf(authorize) })).EnsureSuccessStatusCode();

        factory.Graph.Revoked = true;
        try
        {
            await using (var scope = factory.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<SocialConnectionCheckJob>().RunAsync(default);
        }
        finally
        {
            factory.Graph.Revoked = false;
        }

        var connection = await InDbAsync(db => db.MarketingSocialConnections.AsNoTracking().SingleAsync(c => c.OrgId == org));
        Assert.NotNull(connection.ReconnectRequiredAt);
        Assert.Equal("meta_token_invalid", connection.LastError);
        var next = await AssetAsync(org, owner, "facebook");
        var again = new Uri(await ConnectRequiredAsync(client, next.Id, "facebook"));
        Assert.Equal("rerequest", QueryHelpers.ParseQuery(again.Query)["auth_type"].ToString());
    }
}
