using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Models;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Marketing;
using Casazen.Tests.Unit.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Demo;

public class DemoMarketingSeedTests : IAsyncLifetime
{
    private const string PublicSite = "https://public.example.test/";
    private static readonly DateTime Now = HostScopeScenario.Now.UtcDateTime;
    private static readonly string[] SocialOn = [FeatureFlags.CrmMarketing, FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingSocialPublishing];

    private readonly AppDbContext _db = HostScopeScenario.NewInMemoryDb();
    private HostScopeWorld _world = null!;

    public async Task InitializeAsync()
    {
        _world = await HostScopeScenario.SeedAsync(_db);
        _db.TestDataMarkers.Add(Marker(TestDataEntities.Property, _world.Granted.Id, "villa-lago"));
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    public Task DisposeAsync() => _db.DisposeAsync().AsTask();

    private TestDataMarker Marker(string entityType, Guid entityId, string templateKey) => new()
    {
        OrgId = _world.OrgId,
        EntityType = entityType,
        EntityId = entityId,
        Origin = TestDataOrigins.Showcase,
        TemplateKey = templateKey,
    };

    // Strict: the seed may ask the scope only for the public site of the org, never for a job client or the social service.
    private static IServiceScopeFactory SiteOnlyScopes()
    {
        var entitlements = Mock.Of<IEntitlementService>();
        var sites = new PublicOrgSiteUrls(
            new PublicSiteLinks(Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = PublicSite })),
            Options.Create(new PublicHostOptions()),
            entitlements);
        var provider = new Mock<IServiceProvider>(MockBehavior.Strict);
        provider.Setup(p => p.GetService(typeof(PublicOrgSiteUrls))).Returns(sites);
        var scope = new Mock<IServiceScope>(MockBehavior.Strict);
        scope.SetupGet(s => s.ServiceProvider).Returns(provider.Object);
        scope.Setup(s => s.Dispose());
        var factory = new Mock<IServiceScopeFactory>(MockBehavior.Strict);
        factory.Setup(f => f.CreateScope()).Returns(scope.Object);
        return factory.Object;
    }

    private DemoEnvironmentService Seeder(IServiceScopeFactory? scopes = null, params string[] flags) => new(
        _db,
        Mock.Of<IFileStorage>(),
        Mock.Of<IPropertyComplianceStatusService>(),
        Options.Create(new ComplianceOptions()),
        Mock.Of<IDemoEnvironmentGate>(),
        NullLogger<DemoEnvironmentService>.Instance,
        new FixedTimeProvider(HostScopeScenario.Now),
        scopes ?? SiteOnlyScopes(),
        Mock.Of<ICrmContactIndex>(),
        new MarketingContentStudioTests.Flags(flags),
        Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Development));

    private async Task SeedMarketingAsync(DemoEnvironmentService seeder, bool segments = true, bool campaigns = true, bool assets = true)
    {
        if (segments)
            foreach (var segment in DemoShowcaseCatalog.GuestSegments)
                await seeder.CreateGuestSegmentAsync(_world.OrgId, segment, CancellationToken.None);
        if (campaigns)
            foreach (var campaign in DemoShowcaseCatalog.Campaigns)
                await seeder.CreateCampaignAsync(_world.OrgId, campaign, CancellationToken.None);
        if (assets)
            foreach (var asset in DemoShowcaseCatalog.MarketingStudioAssets)
                await seeder.CreateMarketingAssetAsync(_world.OrgId, _world.OwnerUserId, asset, CancellationToken.None);
        _db.ChangeTracker.Clear();
    }

    private Task<List<TestDataMarker>> MarkersAsync(string entityType) =>
        _db.TestDataMarkers.Where(m => m.OrgId == _world.OrgId && m.EntityType == entityType).ToListAsync();

    private static MarketingStudio Studio(AppDbContext db) => MarketingContentStudioTests.Studio(db, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio);

    private MarketingSocialService Social(params string[] flags) => new(
        _db, MarketingSocialPublishingTests.Publishers(Mock.Of<ISocialPublisher>()), new Mock<IBackgroundJobClient>(MockBehavior.Strict).Object, new MarketingContentStudioTests.Flags(flags),
        new FixedTimeProvider(HostScopeScenario.Now), NullLogger<MarketingSocialService>.Instance);

    [Fact]
    public async Task SegmentAndCampaigns_AreWrittenAsTheCatalogSays_OnTheDemoHouse_AndMarked()
    {
        await SeedMarketingAsync(Seeder(), assets: false);

        var segment = Assert.Single(await _db.GuestSegments.Where(s => s.OrgId == _world.OrgId).ToListAsync());
        Assert.Equal("Ospiti fedeli (DEMO)", segment.Name);
        var condition = JsonSerializer.Deserialize<Condition>(segment.ConditionJson)!;
        var rule = Assert.Single(Assert.Single(condition.Groups).Rules);
        Assert.Equal(("stage", "in"), (rule.FieldId, rule.Operator));
        Assert.Equal(["returning", "loyal"], ((JsonElement)rule.Value!).EnumerateArray().Select(v => v.GetString()));
        Assert.Equal("ospiti-fedeli", Assert.Single(await MarkersAsync(TestDataEntities.GuestSegment), m => m.EntityId == segment.Id).TemplateKey);
        Assert.Contains(await GuestSegmentScope.VisibleAsync(_db, _world.Restricted, CancellationToken.None), s => s.Id == segment.Id);

        var campaigns = await _db.Campaigns.Where(c => c.OrgId == _world.OrgId).ToListAsync();
        var markers = await MarkersAsync(TestDataEntities.Campaign);
        Assert.Equal(DemoShowcaseCatalog.Campaigns.Count, campaigns.Count);
        foreach (var template in DemoShowcaseCatalog.Campaigns)
        {
            var campaign = Assert.Single(campaigns, c => markers.Single(m => m.EntityId == c.Id).TemplateKey == template.Key);
            Assert.Equal(template.Status, campaign.Status);
            Assert.Equal(_world.Granted.Id, campaign.PropertyId);
            Assert.Equal(segment.Id, campaign.SegmentId);
            Assert.Equal(template.Subject, campaign.Subject);
            Assert.Equal(Now.AddDays(template.CreatedOffsetDays), campaign.CreatedAt);
            Assert.Equal(template.ScheduledOffsetDays is { } scheduled ? (DateTime?)Now.AddDays(scheduled) : null, campaign.ScheduledAt);
            Assert.Equal(template.SentOffsetDays is { } sent ? (DateTime?)Now.AddDays(sent) : null, campaign.SentAt);
            Assert.Equal((template.SentCount, template.ErrorCount), (campaign.SentCount, campaign.ErrorCount));
        }

        Assert.Empty(_db.ApprovalQueueItems);
        Assert.Empty(_db.CampaignDeliveries);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Campaign_IsSkippedWithoutItsSegmentOrHouse(bool withSegment, bool withHouse)
    {
        if (!withHouse)
        {
            _db.TestDataMarkers.RemoveRange(await _db.TestDataMarkers.Where(m => m.EntityType == TestDataEntities.Property).ToListAsync());
            await _db.SaveChangesAsync();
        }

        await SeedMarketingAsync(Seeder(), segments: withSegment, assets: false);

        Assert.Empty(_db.Campaigns);
        Assert.Empty(await MarkersAsync(TestDataEntities.Campaign));
    }

    [Fact]
    public async Task StudioAssets_AreReadBackByTheStudio_WithEveryVersion()
    {
        await SeedMarketingAsync(Seeder(), campaigns: false);
        var studio = Studio(_db);

        var assets = await studio.Assets(_world.OrgWide).ToListAsync();
        Assert.Equal(DemoShowcaseCatalog.MarketingStudioAssets.Count, assets.Count);
        var assetMarkers = await MarkersAsync(TestDataEntities.MarketingAsset);
        var segmentId = (await _db.GuestSegments.SingleAsync()).Id;
        foreach (var template in DemoShowcaseCatalog.MarketingStudioAssets)
        {
            var asset = Assert.Single(assets, a => assetMarkers.Single(m => m.EntityId == a.Id).TemplateKey == template.Key);
            Assert.Equal(template.PropertyKey is null ? null : _world.Granted.Id, asset.PropertyId);
            Assert.Equal(template.SubjectKind, asset.SubjectKind);
            Assert.Equal(template.SegmentKey is null ? null : (Guid?)segmentId, asset.SegmentId);
            Assert.Equal(template.Channel, asset.Channel);
            Assert.Equal(template.Subject, asset.Subject);
            Assert.Null(asset.Occurrence);
            Assert.Equal(template.History.Count, asset.Revision);
            Assert.Equal(JsonSerializer.Serialize(MarketingChannelRules.Normalize(template.Content)), JsonSerializer.Serialize(MarketingStudio.CreativeOf(asset)));
            Assert.StartsWith(PublicSite, asset.Destination);
            Assert.Null(asset.ApprovedAt);
            Assert.Equal(Now, asset.UpdatedAt);
        }

        var email = Assert.Single(assets, a => assetMarkers.Single(m => m.EntityId == a.Id).TemplateKey == "email-autunno");
        var revisions = await studio.RevisionsAsync(_world.OrgWide, email.Id, CancellationToken.None);
        Assert.Equal([3, 2, 1], revisions.Select(r => r.Number));
        Assert.Equal([MarketingStudio.RevisionSources.Manual, MarketingStudio.RevisionSources.Refined, MarketingStudio.RevisionSources.Generated],
            revisions.Select(r => r.Source));
        Assert.Equal(3, revisions.Select(r => JsonSerializer.Serialize(r.Content)).Distinct().Count());
        Assert.Equal(email.Subject, revisions[0].Subject);
        Assert.NotEqual(email.Subject, revisions[2].Subject);
        Assert.True(revisions[2].CreatedAt < revisions[1].CreatedAt && revisions[1].CreatedAt < revisions[0].CreatedAt);
        var authors = await _db.MarketingAssetRevisions.Where(r => r.AssetId == email.Id).OrderBy(r => r.Number).Select(r => r.CreatedBy).ToListAsync();
        Assert.Equal(new string?[] { null, _world.OwnerUserId, _world.OwnerUserId }, authors);
        Assert.Equal(3, (await MarkersAsync(TestDataEntities.MarketingAssetRevision)).Count(m => m.TemplateKey == "email-autunno"));
    }

    [Fact]
    public async Task SubmittedEmail_WaitsInTheQueueAsItsCampaign()
    {
        await SeedMarketingAsync(Seeder(), campaigns: false);
        var template = Assert.Single(DemoShowcaseCatalog.MarketingStudioAssets, a => a.SubmittedForApproval);
        var assetMarker = Assert.Single(await MarkersAsync(TestDataEntities.MarketingAsset), m => m.TemplateKey == template.Key);
        var asset = await _db.MarketingAssets.SingleAsync(a => a.Id == assetMarker.EntityId);

        var campaign = await _db.Campaigns.SingleAsync(c => c.Id == asset.CampaignId);
        Assert.Equal(CampaignStatus.PendingApproval, campaign.Status);
        Assert.Equal((asset.Subject, _world.Granted.Id), (campaign.Subject, campaign.PropertyId));
        Assert.Contains(System.Net.WebUtility.HtmlEncode("QUESTA È UNA EMAIL DI TEST"), campaign.Body, StringComparison.Ordinal);
        var item = await _db.ApprovalQueueItems.SingleAsync();
        Assert.Equal((ApprovalItemTypes.Campaign, campaign.Id, ApprovalStatus.Pending), (item.ItemType, item.ItemId, item.Status));
        Assert.Equal(ApprovalQueueRules.CampaignTextOf(campaign.Subject, campaign.Body), item.ContentText);
        Assert.Equal((ApprovalOriginActions.ApproveCampaign, _world.Granted.Id), (item.OriginAction, item.PropertyId));
        Assert.Equal(template.Key, Assert.Single(await MarkersAsync(TestDataEntities.Campaign)).TemplateKey);
        Assert.Equal(template.Key, Assert.Single(await MarkersAsync(TestDataEntities.ApprovalQueueItem)).TemplateKey);
    }

    [Fact]
    public async Task ScheduledPost_WithSocialOn_IsListedAndLocksItsContent()
    {
        await SeedMarketingAsync(Seeder(SiteOnlyScopes(), SocialOn), campaigns: false);
        var studio = Studio(_db);
        var social = Assert.Single(await studio.Assets(_world.OrgWide).ToListAsync(), a => MarketingChannels.IsSocial(a.Channel) && a.PropertyId != null);

        var post = Assert.Single(await Social(SocialOn).PostsAsync(_world.OrgWide, studio, null, CancellationToken.None));
        Assert.Equal(social.Id, post.AssetId);
        Assert.Equal(nameof(SocialPostStatus.Scheduled), post.Status);
        Assert.Equal(Now.AddDays(3), post.ScheduledAt);
        Assert.Equal([social.Channel], post.Platforms);
        Assert.Equal(Now, social.ApprovedAt);
        Assert.Equal("post-vendemmia", Assert.Single(await MarkersAsync(TestDataEntities.MarketingSocialPost)).TemplateKey);

        var refused = await Assert.ThrowsAsync<DomainConflictException>(() => studio.UpdateContentAsync(_world.OrgWide, social.Id,
            new ContentEdit("Altro titolo TEST", MarketingStudio.CreativeOf(social)), _world.OwnerUserId, CancellationToken.None));
        Assert.Equal("marketing_asset_scheduled", refused.Code);
    }

    [Fact]
    public async Task WithSocialPublishingOff_NoPostIsWritten_AndTheAssetStaysEditable()
    {
        await SeedMarketingAsync(Seeder(SiteOnlyScopes(), FeatureFlags.CrmMarketing, FeatureFlags.MarketingContentStudio), campaigns: false);
        var studio = Studio(_db);
        var social = Assert.Single(await studio.Assets(_world.OrgWide).ToListAsync(), a => MarketingChannels.IsSocial(a.Channel) && a.PropertyId != null);

        Assert.Empty(_db.MarketingSocialPosts);
        Assert.Null(social.ApprovedAt);
        var edited = await studio.UpdateContentAsync(_world.OrgWide, social.Id,
            new ContentEdit("Altro titolo TEST", MarketingStudio.CreativeOf(social)), _world.OwnerUserId, CancellationToken.None);
        Assert.Equal(2, edited.Revision);
    }

    [Fact]
    public async Task Asset_WithoutTheSiteService_IsStillWritten_WithoutALink()
    {
        await SeedMarketingAsync(Seeder(Mock.Of<IServiceScopeFactory>()), campaigns: false);

        Assert.All(await _db.MarketingAssets.ToListAsync(), a => Assert.Null(a.Destination));
        Assert.Equal(DemoShowcaseCatalog.MarketingStudioAssets.Count, await _db.MarketingAssets.CountAsync());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Asset_IsSkippedWithoutItsHouseOrNamedSegment(bool withSegment, bool withHouse)
    {
        if (!withHouse)
        {
            _db.TestDataMarkers.RemoveRange(await _db.TestDataMarkers.Where(m => m.EntityType == TestDataEntities.Property).ToListAsync());
            await _db.SaveChangesAsync();
        }

        await SeedMarketingAsync(Seeder(SiteOnlyScopes(), SocialOn), segments: withSegment, campaigns: false);

        var named = DemoShowcaseCatalog.MarketingStudioAssets.Where(a => a.SegmentKey is not null).Select(a => a.Key).ToList();
        var markers = await MarkersAsync(TestDataEntities.MarketingAsset);
        if (withHouse)
        {
            Assert.DoesNotContain(markers, m => named.Contains(m.TemplateKey!));
            Assert.All(await _db.MarketingAssets.ToListAsync(), a => Assert.Null(a.SegmentId));
        }
        else
        {
            // Only the content about no house is written without the houses.
            var withoutHouse = DemoShowcaseCatalog.MarketingStudioAssets.Where(a => a.PropertyKey is null).Select(a => a.Key).ToList();
            Assert.Equal(withoutHouse.Order(), markers.Select(m => m.TemplateKey!).Order());
            Assert.All(await _db.MarketingAssets.ToListAsync(), a => Assert.Equal((null, MarketingSubjectKinds.Brand), (a.PropertyId, a.SubjectKind)));
            Assert.Empty(_db.MarketingSocialPosts);
        }

        Assert.Equal(await _db.MarketingAssets.CountAsync(), markers.Count);
    }

    [Fact]
    public async Task EveryMarketingScenario_HasAShowcaseMarker()
    {
        await SeedMarketingAsync(Seeder(SiteOnlyScopes(), SocialOn));

        string[] scenarios =
        [
            DemoShowcaseCatalog.Scenario.CampaignDraft,
            DemoShowcaseCatalog.Scenario.CampaignApproved,
            DemoShowcaseCatalog.Scenario.CampaignSent,
            DemoShowcaseCatalog.Scenario.MarketingStudioEmail,
            DemoShowcaseCatalog.Scenario.MarketingStudioSocial,
        ];
        var keysOf = DemoShowcaseCatalog.GuestSegments.Select(s => (s.Key, s.Scenario))
            .Concat(DemoShowcaseCatalog.Campaigns.Select(c => (c.Key, c.Scenario)))
            .Concat(DemoShowcaseCatalog.MarketingStudioAssets.Select(a => (a.Key, a.Scenario)))
            .ToLookup(x => x.Scenario, x => x.Key);
        var marked = await _db.TestDataMarkers
            .Where(m => m.OrgId == _world.OrgId && m.Origin == TestDataOrigins.Showcase && m.EntityType != TestDataEntities.Property)
            .Select(m => m.TemplateKey)
            .ToListAsync();

        Assert.All(scenarios, scenario => Assert.Contains(marked, key => keysOf[scenario].Contains(key)));
    }
}
