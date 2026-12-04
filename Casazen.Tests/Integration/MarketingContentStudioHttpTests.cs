using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class MarketingContentStudioFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:CrmMarketing"] = "true",
            ["Features:MarketingContentStudio"] = "true",
            ["Features:MarketingSocialPublishing"] = "true",
        }));
        builder.ConfigureTestServices(services =>
        {
            RemoveAllOf<ISocialPublisher>(services);
            services.AddSingleton<ISocialPublisher, StubPublisher>();
        });
    }

    private sealed class StubPublisher : ISocialPublisher
    {
        public string Name => "stub";
        public bool IsConfigured => true;

        public Task<SocialProfile> CreateProfileAsync(string title, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SocialProfile("key-" + title, null));

        public Task<Uri> LinkUrlAsync(string profileKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Uri("https://link.example.org/connect"));

        public Task<IReadOnlyList<SocialAccount>> AccountsAsync(string profileKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SocialAccount>>([new("facebook", "Villa", null, null)]);

        public Task<SocialPublishResult> PublishAsync(string profileKey, SocialPublishRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SocialPublishResult("stub", request.Platforms.Select(p => new SocialPlatformResult(p, true, null, null)).ToList()));
    }
}

public class MarketingContentStudioHttpTests(MarketingContentStudioFactory factory, MarketingWorkflowFactory flagsOff)
    : IClassFixture<MarketingContentStudioFactory>, IClassFixture<MarketingWorkflowFactory>
{
    private static async Task<MarketingAsset> SeedAssetAsync(CasazenWebApplicationFactory app, Guid org, Guid propertyId, string channel)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var property = await db.Properties.SingleAsync(p => p.Id == propertyId);
        property.PhotoUrls = ["https://cdn.example.org/villa/1.jpg"];
        var asset = new MarketingAsset
        {
            OrgId = org,
            PropertyId = propertyId,
            SegmentId = Guid.NewGuid(),
            Channel = channel,
            Subject = "Autunno",
            Body = "Vendemmia",
            ContentJson = """{"headline":"Ottobre","body":"Vendemmia","hashtags":["Lucca"],"mediaUrls":["https://cdn.example.org/villa/1.jpg"]}""",
            Revision = 1,
        };
        db.MarketingAssets.Add(asset);
        await db.SaveChangesAsync();
        return asset;
    }

    [Fact]
    public async Task TheStudioAndThePublishingAreHiddenWhileTheirFlagsAreOff()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(flagsOff);
        var property = await flagsOff.SeedPropertyAsync(owner);
        var asset = await SeedAssetAsync(flagsOff, org, property.Id, "facebook");
        using var client = flagsOff.CreateAuthenticatedClient(owner, roles: "PropertyOwner");

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/campaigns/social")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/campaigns/studio/assets/{asset.Id}/revisions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"/api/campaigns/studio/assets/{asset.Id}/content",
            new { subject = "x", content = new { body = "y" } })).StatusCode);
    }

    [Fact]
    public async Task HostEditsThePostSchedulesItAndCancelsBeforeItLeaves()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var (stranger, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var property = await factory.SeedPropertyAsync(owner);
        var asset = await SeedAssetAsync(factory, org, property.Id, "facebook");
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        using var other = factory.CreateAuthenticatedClient(stranger, roles: "PropertyOwner");

        var edit = await client.PutAsJsonAsync($"/api/campaigns/studio/assets/{asset.Id}/content", new
        {
            subject = "Autunno in villa",
            content = new
            {
                headline = "Ottobre tra le colline",
                body = "Vendemmia e camino.",
                hashtags = new[] { "#Lucca", "Toscana" },
                mediaUrls = new[] { "https://cdn.example.org/villa/1.jpg" }
            },
            baseRevision = 1,
        });
        edit.EnsureSuccessStatusCode();
        var view = await edit.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, view.GetProperty("revision").GetInt32());
        Assert.Equal("Toscana", view.GetProperty("content").GetProperty("hashtags")[1].GetString());

        var stale = await client.PutAsJsonAsync($"/api/campaigns/studio/assets/{asset.Id}/content",
            new { subject = "x", content = new { body = "y" }, baseRevision = 1 });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/campaigns/studio/assets/{asset.Id}/revisions")).StatusCode);
        var revisions = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/studio/assets/{asset.Id}/revisions");
        Assert.Equal("manual", revisions[0].GetProperty("source").GetString());

        (await client.PostAsync("/api/campaigns/social/connect", null)).EnsureSuccessStatusCode();
        var publish = await client.PostAsJsonAsync($"/api/campaigns/social/assets/{asset.Id}/publish",
            new { platforms = new[] { "facebook" }, scheduledAt = DateTime.UtcNow.AddDays(1) });
        publish.EnsureSuccessStatusCode();
        var post = await publish.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Scheduled", post.GetProperty("status").GetString());
        var postId = post.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/campaigns/social/assets/{asset.Id}/publish",
            new { platforms = new[] { "facebook" } })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"/api/campaigns/social/posts/{postId}/cancel", null)).StatusCode);
        (await client.PostAsync($"/api/campaigns/social/posts/{postId}/cancel", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync($"/api/campaigns/social/posts/{postId}/cancel", null)).StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var social = scope.ServiceProvider.GetRequiredService<Casazen.Infrastructure.Services.MarketingSocialService>();
        scope.ServiceProvider.GetRequiredService<Casazen.Core.Multitenancy.IBackgroundTenantScope>().EnterOrg(org);
        Assert.False(await social.RunAsync(postId, default));
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(SocialPostStatus.Cancelled, (await db.MarketingSocialPosts.AsNoTracking().SingleAsync(p => p.Id == postId)).Status);
    }
}
