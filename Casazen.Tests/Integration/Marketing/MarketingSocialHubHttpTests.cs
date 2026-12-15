using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Meta;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class SocialHubFactory : CasazenWebApplicationFactory
{
    public FakeGraph Graph { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:CrmMarketing"] = "true",
            ["Features:MarketingContentStudio"] = "true",
            ["Features:MarketingSocialPublishing"] = "true",
            ["Features:MarketingSocialHub"] = "true",
            ["Social:Provider"] = "meta",
            ["Social:Meta:AppId"] = FakeGraph.AppId,
            ["Social:Meta:AppSecret"] = FakeGraph.AppSecret,
            ["Social:Meta:ConfigId"] = "778899",
            ["Social:Meta:ApiVersion"] = "v27.0",
            ["Social:Meta:RedirectUri"] = MetaSocialFactory.RedirectUri,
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

public class MarketingSocialHubHttpTests(SocialHubFactory factory) : IClassFixture<SocialHubFactory>
{
    private const string ReturnPath = "/app/short-rent/crm/social";

    [PostgresFact]
    public async Task BasePublishesAManualFacebookPostButCannotUseCampaignsOrLinkedIn()
    {
        var (owner, org, client) = await ConnectedOwnerAsync(directOnly: true);
        var privateAsset = await AssetAsync(org, owner, "email");
        var draft = new { propertyId = privateAsset.PropertyId, channel = "facebook", brief = "Vendemmia in villa" };
        var created = await client.PostAsJsonAsync("/api/campaigns/studio/social", draft);
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var assets = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/studio/assets");
        Assert.Equal(id, Assert.Single(assets.EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/campaigns/studio/assets/{privateAsset.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/campaigns/studio/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/campaigns/studio/generate", draft)).StatusCode);
        var invalid = await client.PostAsJsonAsync("/api/campaigns/studio/social",
            new { propertyId = privateAsset.PropertyId, channel = "linkedin", brief = "Vendemmia" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);

        var published = await client.PostAsJsonAsync($"/api/campaigns/social/assets/{id}/publish",
            new { platforms = new[] { "facebook" }, returnPath = ReturnPath });
        published.EnsureSuccessStatusCode();
        var postId = (await published.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("post").GetProperty("id").GetGuid();
        await RunJobAsync(org, postId);
        var post = await InDbAsync(db => db.MarketingSocialPosts.AsNoTracking().SingleAsync(p => p.Id == postId));
        Assert.Equal(SocialPostStatus.Published, post.Status);
    }

    [PostgresFact]
    public async Task FailedPost_IsListed_TheRetryGoesThroughTheSameMetaLogin_AndPublishesOnlyTheFailedPlatforms()
    {
        var (owner, org, client) = await ConnectedOwnerAsync();
        var asset = await AssetAsync(org, owner, "instagram");

        var publish = await client.PostAsJsonAsync($"/api/campaigns/social/assets/{asset.Id}/publish",
            new { platforms = new[] { "instagram", "facebook" }, returnPath = ReturnPath });
        publish.EnsureSuccessStatusCode();
        var postId = (await publish.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("post").GetProperty("id").GetGuid();

        factory.Graph.Revoked = true;
        try
        {
            await RunJobAsync(org, postId);
        }
        finally
        {
            factory.Graph.Revoked = false;
        }

        var failed = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/social/posts/list?status=failed&platform=facebook");
        var item = Assert.Single(failed.GetProperty("items").EnumerateArray());
        Assert.Equal(postId, item.GetProperty("id").GetGuid());
        Assert.True(item.GetProperty("canRetry").GetBoolean());
        Assert.False(item.GetProperty("canReschedule").GetBoolean());
        Assert.Equal("Autunno", item.GetProperty("subject").GetString());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("next").ValueKind);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>("/api/campaigns/social/posts/list?status=scheduled")).GetProperty("items").EnumerateArray());

        var retry = await client.PostAsJsonAsync($"/api/campaigns/social/posts/{postId}/retry", new { returnPath = ReturnPath });
        retry.EnsureSuccessStatusCode();
        var login = await retry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("connect_required", login.GetProperty("outcome").GetString());
        var authorize = new Uri(login.GetProperty("authorizeUrl").GetString()!);
        Assert.Equal("rerequest", QueryHelpers.ParseQuery(authorize.Query)["auth_type"].ToString());

        var complete = await client.PostAsJsonAsync("/api/campaigns/social/meta/complete",
            new { code = "auth-code", state = QueryHelpers.ParseQuery(authorize.Query)["state"].ToString() });
        complete.EnsureSuccessStatusCode();
        var done = await complete.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(ReturnPath, done.GetProperty("returnPath").GetString());
        var retried = done.GetProperty("publish").GetProperty("post");
        Assert.Equal(["instagram", "facebook"], retried.GetProperty("platforms").EnumerateArray().Select(p => p.GetString()).Order().Reverse());

        var listed = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/social/posts/list?status=failed");
        Assert.False(Assert.Single(listed.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == postId)
            .GetProperty("canRetry").GetBoolean());
        var again = await client.PostAsJsonAsync($"/api/campaigns/social/posts/{postId}/retry", new { returnPath = ReturnPath });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("marketing_social_not_retryable", await again.Content.ReadAsStringAsync());
    }

    [PostgresFact]
    public async Task ScheduledPost_IsMoved_ThenCancelled_AndCannotBeMovedAnyMore()
    {
        var (owner, org, client) = await ConnectedOwnerAsync();
        var asset = await AssetAsync(org, owner, "facebook");
        var at = DateTime.UtcNow.AddDays(3);

        var publish = await client.PostAsJsonAsync($"/api/campaigns/social/assets/{asset.Id}/publish",
            new { platforms = new[] { "facebook" }, scheduledAt = at, returnPath = ReturnPath });
        publish.EnsureSuccessStatusCode();
        var body = await publish.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("scheduled", body.GetProperty("outcome").GetString());
        var postId = body.GetProperty("post").GetProperty("id").GetGuid();

        var later = at.AddDays(2);
        var moved = await client.PatchAsJsonAsync($"/api/campaigns/social/posts/{postId}", new { scheduledAt = later });
        moved.EnsureSuccessStatusCode();
        var stored = await InDbAsync(db => db.MarketingSocialPosts.AsNoTracking().SingleAsync(p => p.Id == postId));
        Assert.Equal(SocialPostStatus.Scheduled, stored.Status);
        Assert.Equal(later, stored.ScheduledAt!.Value, TimeSpan.FromSeconds(1));

        var tooSoon = await client.PatchAsJsonAsync($"/api/campaigns/social/posts/{postId}", new { scheduledAt = DateTime.UtcNow });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooSoon.StatusCode);

        (await client.PostAsync($"/api/campaigns/social/posts/{postId}/cancel", null)).EnsureSuccessStatusCode();
        var cancelled = await client.PatchAsJsonAsync($"/api/campaigns/social/posts/{postId}", new { scheduledAt = later.AddDays(1) });
        Assert.Equal(HttpStatusCode.Conflict, cancelled.StatusCode);
        Assert.Contains("marketing_social_not_reschedulable", await cancelled.Content.ReadAsStringAsync());

        var assets = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/studio/assets");
        var view = Assert.Single(assets.EnumerateArray(), a => a.GetProperty("id").GetGuid() == asset.Id);
        Assert.Equal(postId, view.GetProperty("latestPost").GetProperty("id").GetGuid());
        Assert.Equal("Cancelled", view.GetProperty("latestPost").GetProperty("status").GetString());
    }

    [PostgresFact]
    public async Task AnotherOrganisation_SeesNone_AndCannotRetryOrMoveThePost()
    {
        var (owner, org, client) = await ConnectedOwnerAsync();
        var asset = await AssetAsync(org, owner, "facebook");
        var publish = await client.PostAsJsonAsync($"/api/campaigns/social/assets/{asset.Id}/publish",
            new { platforms = new[] { "facebook" }, scheduledAt = DateTime.UtcNow.AddDays(2), returnPath = ReturnPath });
        var postId = (await publish.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("post").GetProperty("id").GetGuid();

        var (stranger, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var other = factory.CreateAuthenticatedClient(stranger, roles: "PropertyOwner");

        Assert.Empty((await other.GetFromJsonAsync<JsonElement>("/api/campaigns/social/posts/list")).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"/api/campaigns/social/posts/{postId}/retry", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.PatchAsJsonAsync($"/api/campaigns/social/posts/{postId}", new { scheduledAt = DateTime.UtcNow.AddDays(5) })).StatusCode);
    }

    [PostgresFact]
    public async Task AWrongFilter_IsRejectedWithItsCode()
    {
        var (_, _, client) = await ConnectedOwnerAsync();

        var response = await client.GetAsync("/api/campaigns/social/posts/list?platform=email");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("marketing_social_filter_invalid", await response.Content.ReadAsStringAsync());
    }

    private async Task<(string Owner, Guid Org, HttpClient Client)> ConnectedOwnerAsync(bool directOnly = false)
    {
        factory.Graph.MetaUserId = RandomNumberGenerator.GetInt32(100_000, int.MaxValue).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        if (directOnly)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var workspace = await db.Orgs.SingleAsync(o => o.Id == org);
            workspace.CommercialCatalog = CommercialCatalogs.Base31;
            workspace.CommercialRoomAllowance = 1;
            workspace.PlanTier = PlanTier.Starter;
            workspace.CommercialPaymentConfirmed = true;
            workspace.SubscriptionId = $"sub_{Guid.NewGuid():N}";
            workspace.SubscriptionStatus = SubscriptionStatus.Active;
            workspace.CommercialPaidAddonsJson = "[]";
            await db.SaveChangesAsync();
        }
        var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var connect = await client.PostAsJsonAsync("/api/campaigns/social/connect", new { returnPath = ReturnPath });
        connect.EnsureSuccessStatusCode();
        var url = new Uri((await connect.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!);
        var complete = await client.PostAsJsonAsync("/api/campaigns/social/meta/complete",
            new { code = "auth-code", state = QueryHelpers.ParseQuery(url.Query)["state"].ToString() });
        complete.EnsureSuccessStatusCode();
        return (owner, org, client);
    }

    private async Task<MarketingAsset> AssetAsync(Guid org, string owner, string channel)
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

    private async Task RunJobAsync(Guid org, Guid postId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(org);
        await scope.ServiceProvider.GetRequiredService<MarketingSocialService>().RunAsync(postId, default);
    }

    private async Task<T> InDbAsync<T>(Func<AppDbContext, Task<T>> read)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}

public class MarketingSocialHubOffHttpTests(MetaSocialFactory factory) : IClassFixture<MetaSocialFactory>
{
    [PostgresFact]
    public async Task WithTheHubOff_TheNewEndpointsAreNotThere()
    {
        var (owner, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/campaigns/social/posts/list")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/campaigns/social/posts/{Guid.NewGuid()}/retry", new { })).StatusCode);
    }
}
