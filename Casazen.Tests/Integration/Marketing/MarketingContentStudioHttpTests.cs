using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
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
            ["Social:Provider"] = "stub",
        }));
        builder.ConfigureTestServices(services =>
        {
            RemoveAllOf<ISocialPublisher>(services);
            services.AddSingleton<ISocialPublisher, StubPublisher>();
        });
    }

    private sealed class StubPublisher : ISocialPublisher, IHostedSocialLink
    {
        public string Name => "stub";
        public bool IsConfigured => true;
        public IReadOnlyList<string> Platforms => ["instagram", "facebook"];

        public Task<SocialProfile> CreateProfileAsync(string title, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SocialProfile("key-" + title, null));

        public Task<Uri> LinkUrlAsync(string profileKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Uri("https://link.example.org/connect"));

        public Task<IReadOnlyList<SocialAccount>> AccountsAsync(SocialCredential credential, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SocialAccount>>([new("facebook", "Villa", null, null)]);

        public Task<SocialPublishResult> PublishAsync(SocialCredential credential, SocialPublishRequest request, ISocialPublishProgress progress,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new SocialPublishResult("stub", request.Platforms.Select(p => new SocialPlatformResult(p, true, null, null)).ToList(), []));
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
        var answer = await publish.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("scheduled", answer.GetProperty("outcome").GetString());
        var post = answer.GetProperty("post");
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
        Assert.False((await social.RunAsync(postId, default)).RunAgain);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(SocialPostStatus.Cancelled, (await db.MarketingSocialPosts.AsNoTracking().SingleAsync(p => p.Id == postId)).Status);
    }

    private static async Task<(MarketingAsset Asset, Guid Campaign)> SubmittedStudioEmailAsync(CasazenWebApplicationFactory app, HttpClient client, Guid org, Guid propertyId)
    {
        Guid assetId;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var segment = new GuestSegment { OrgId = org, Name = "Ospiti di ritorno", ConditionJson = """{"version":"1.0","groups":[]}""" };
            var asset = new MarketingAsset
            {
                OrgId = org,
                PropertyId = propertyId,
                SegmentId = segment.Id,
                Channel = "email",
                Subject = "Autunno sul lago",
                Body = "Abbiamo acceso il camino.",
                ContentJson = """{"headline":"Torna sul lago","preheader":"Un weekend lento","body":"Abbiamo acceso il camino.","callToAction":"Scopri le date"}""",
                Destination = "https://villa.example.org",
                Revision = 1,
            };
            db.GuestSegments.Add(segment);
            db.MarketingAssets.Add(asset);
            await db.SaveChangesAsync();
            assetId = asset.Id;
        }

        var draft = await client.PostAsJsonAsync($"/api/campaigns/studio/assets/{assetId}/draft", new { });
        draft.EnsureSuccessStatusCode();
        var campaignId = (await draft.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await client.PostAsync($"/api/campaigns/{campaignId}/submit", null)).EnsureSuccessStatusCode();
        await using var read = app.Services.CreateAsyncScope();
        return (await read.ServiceProvider.GetRequiredService<AppDbContext>().MarketingAssets.AsNoTracking().SingleAsync(a => a.Id == assetId), campaignId);
    }

    private static JsonElement QueueItemOf(JsonElement queue, Guid campaignId) =>
        queue.EnumerateArray().Single(i => i.GetProperty("itemId").GetGuid() == campaignId);

    [Fact]
    public async Task ACampaignInApproval_IsEditedInTheStudioFromTheQueue_AndApprovedAsTheStudioRendersIt()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var property = await factory.SeedPropertyAsync(owner);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var (asset, campaignId) = await SubmittedStudioEmailAsync(factory, client, org, property.Id);

        var pending = QueueItemOf(await client.GetFromJsonAsync<JsonElement>("/api/approval-queue"), campaignId);
        Assert.Equal(asset.Id, pending.GetProperty("studioAssetId").GetGuid());
        var refused = await client.PostAsJsonAsync($"/api/campaigns/studio/assets/{asset.Id}/draft", new { subject = "Altro oggetto" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("marketing_campaign_in_approval", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        (await client.PutAsJsonAsync($"/api/campaigns/studio/assets/{asset.Id}/content", new
        {
            subject = "Autunno sul lago, ancora",
            content = new { headline = "Il camino ci aspetta", body = "Weekend lenti fino a novembre.", callToAction = "Scopri le date" },
            baseRevision = 1,
        })).EnsureSuccessStatusCode();

        var edited = QueueItemOf(await client.GetFromJsonAsync<JsonElement>("/api/approval-queue"), campaignId);
        Assert.Equal(asset.Id, edited.GetProperty("studioAssetId").GetGuid());
        Assert.StartsWith("Autunno sul lago, ancora\n\n", edited.GetProperty("editedContentText").GetString());
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rendered = (await db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == campaignId)).Body;
        Assert.Contains("Weekend lenti fino a novembre.", rendered);

        var approve = await client.PostAsync($"/api/approval-queue/{edited.GetProperty("id").GetGuid()}/approve", null);
        approve.EnsureSuccessStatusCode();
        Assert.Equal(asset.Id, (await approve.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("studioAssetId").GetGuid());
        var approved = await db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == campaignId);
        Assert.Equal((CampaignStatus.Approved, "Autunno sul lago, ancora", rendered), (approved.Status, approved.Subject, approved.Body));

        (await client.PutAsJsonAsync($"/api/campaigns/studio/assets/{asset.Id}/content",
            new
            {
                subject = "Dopo l'approvazione",
                content = new { headline = "Il camino ci aspetta", body = "Parte la versione nuova.", callToAction = "Scopri le date" },
            })).EnsureSuccessStatusCode();
        var saved = await db.MarketingAssets.AsNoTracking().SingleAsync(a => a.Id == asset.Id);
        Assert.Equal((3, "Dopo l'approvazione"), (saved.Revision, saved.Subject));
        var followed = await db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == campaignId);
        Assert.Equal((CampaignStatus.Approved, "Dopo l'approvazione"), (followed.Status, followed.Subject));
        Assert.Contains("Parte la versione nuova.", followed.Body);
    }

    private static async Task StudioSaveAsync(HttpClient client, Guid assetId) =>
        (await client.PutAsJsonAsync($"/api/campaigns/studio/assets/{assetId}/content", new
        {
            subject = "Autunno sul lago, ancora",
            content = new { headline = "Il camino ci aspetta", preheader = "Weekend lenti", body = "Weekend lenti fino a novembre.", callToAction = "Scopri le date" },
            baseRevision = 1,
        })).EnsureSuccessStatusCode();

    [Fact]
    public async Task AStudioVersionPutBackToTheOriginalInTheQueue_IsApprovedAsTheOriginal()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var property = await factory.SeedPropertyAsync(owner);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var (asset, campaignId) = await SubmittedStudioEmailAsync(factory, client, org, property.Id);
        await StudioSaveAsync(client, asset.Id);

        var item = QueueItemOf(await client.GetFromJsonAsync<JsonElement>("/api/approval-queue"), campaignId);
        var original = item.GetProperty("contentText").GetString()!;
        Assert.True(ApprovalQueueRules.TryParseCampaignText(original, out var originalSubject, out var originalBody));
        var putBack = await client.PutAsJsonAsync($"/api/approval-queue/{item.GetProperty("id").GetGuid()}/edit", new { text = original });
        putBack.EnsureSuccessStatusCode();
        Assert.Equal(JsonValueKind.Null, (await putBack.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("editedContentText").ValueKind);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.NotEqual(originalBody, (await db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == campaignId)).Body);

        (await client.PostAsync($"/api/approval-queue/{item.GetProperty("id").GetGuid()}/approve", null)).EnsureSuccessStatusCode();

        var approved = await db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == campaignId);
        Assert.Equal((CampaignStatus.Approved, originalSubject, originalBody), (approved.Status, approved.Subject, approved.Body));
    }

    [Fact]
    public async Task ASubjectChangedInTheQueueAfterAStudioSave_KeepsTheStudioBodyByteForByte()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var property = await factory.SeedPropertyAsync(owner);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var (asset, campaignId) = await SubmittedStudioEmailAsync(factory, client, org, property.Id);
        await StudioSaveAsync(client, asset.Id);

        var item = QueueItemOf(await client.GetFromJsonAsync<JsonElement>("/api/approval-queue"), campaignId);
        Assert.True(ApprovalQueueRules.TryParseCampaignText(item.GetProperty("editedContentText").GetString(), out _, out var studioBody));
        Assert.Contains("mso-hide:all", studioBody);
        var subjectOnly = await client.PutAsJsonAsync($"/api/approval-queue/{item.GetProperty("id").GetGuid()}/edit",
            new { text = ApprovalQueueRules.CampaignTextOf("Ultimi weekend sul lago", studioBody), bodyFormat = "html" });
        subjectOnly.EnsureSuccessStatusCode();
        Assert.Equal(ApprovalQueueRules.CampaignTextOf("Ultimi weekend sul lago", studioBody),
            (await subjectOnly.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("editedContentText").GetString());

        (await client.PostAsync($"/api/approval-queue/{item.GetProperty("id").GetGuid()}/approve", null)).EnsureSuccessStatusCode();

        await using var scope = factory.Services.CreateAsyncScope();
        var approved = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Campaigns.AsNoTracking().SingleAsync(c => c.Id == campaignId);
        Assert.Equal((CampaignStatus.Approved, "Ultimi weekend sul lago", studioBody), (approved.Status, approved.Subject, approved.Body));
    }

    [Fact]
    public async Task AContentOpensByItsOwnLink_OnlyWithinTheHostScope_AndADraftIsFoundOnlyThere()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var (stranger, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var property = await factory.SeedPropertyAsync(owner);
        var asset = await SeedAssetAsync(factory, org, property.Id, "facebook");
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        using var other = factory.CreateAuthenticatedClient(stranger, roles: "PropertyOwner");

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/studio/assets/{asset.Id}");
        Assert.Equal(asset.Id, view.GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/campaigns/studio/assets/{asset.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/campaigns/studio/assets/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"/api/campaigns/studio/assets/{asset.Id}/draft", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/campaigns/studio/assets/{Guid.NewGuid()}/draft", new { })).StatusCode);
    }

    [Fact]
    public async Task WithTheStudioOff_TheQueueDoesNotPointToIt_AndItsLinkIsHidden()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(flagsOff);
        var property = await flagsOff.SeedPropertyAsync(owner);
        using var client = flagsOff.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var (asset, campaignId) = await SubmittedStudioEmailAsync(flagsOff, client, org, property.Id);

        var item = QueueItemOf(await client.GetFromJsonAsync<JsonElement>("/api/approval-queue"), campaignId);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("studioAssetId").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/campaigns/studio/assets/{asset.Id}")).StatusCode);
    }
}
