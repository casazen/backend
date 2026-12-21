using System.Text.Json;
using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Casazen.Tests.Unit.Marketing;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

// The marketing tables have no foreign key to their house, and a campaign goes with its group by cascade: the reset deletes the showcase rows
// itself, on a real database, and must never take a host row with them.
public class DemoMarketingResetPostgresTests : IAsyncLifetime
{
    private static readonly DateTime At = new(2026, 11, 6, 9, 0, 0, DateTimeKind.Utc);
    private static readonly string[] SocialOn = [FeatureFlags.CrmMarketing, FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingSocialPublishing];

    private static readonly string[] MarketingTypes =
    [
        TestDataEntities.GuestSegment,
        TestDataEntities.Campaign,
        TestDataEntities.MarketingAsset,
        TestDataEntities.MarketingAssetRevision,
        TestDataEntities.MarketingSocialPost,
    ];

    private PostgresTestDatabase? _database;

    public async Task InitializeAsync() => _database = await PostgresTestDatabase.CreateMigratedAsync("demomktreset");

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private AppDbContext NewDb() => new(_database!.CreateOptions(), tenantContext: null, TestDataProtection.Shared);

    private static DemoEnvironmentService Service(AppDbContext db, params string[] flags) => new(
        db,
        Mock.Of<IFileStorage>(),
        Mock.Of<IPropertyComplianceStatusService>(),
        Options.Create(new ComplianceOptions()),
        Mock.Of<IDemoEnvironmentGate>(g => g.IsAvailable),
        NullLogger<DemoEnvironmentService>.Instance,
        new FixedTimeProvider(new DateTimeOffset(At)),
        Mock.Of<IServiceScopeFactory>(),
        Mock.Of<ICrmContactIndex>(),
        new MarketingContentStudioTests.Flags(flags),
        Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Development));

    private sealed record World(Guid OrgId, string OwnerId, Guid ShowcaseHouse, Guid HostHouse);

    private async Task<World> HousesAsync(string ownerId)
    {
        var kit = new OrgInvitationTestKit(() => _database!.CreateContext());
        var (org, owner) = await kit.SeedOwnerOrgAsync(ownerId);
        await using var db = NewDb();
        var lake = HostScopeScenario.NewProperty(org.Id, owner.Id, "Villa Lago (demo)");
        var own = HostScopeScenario.NewProperty(org.Id, owner.Id, "Casa del host");
        db.Properties.AddRange(lake, own);
        db.TestDataMarkers.Add(Marker(org.Id, TestDataEntities.Property, lake.Id, "villa-lago"));
        await db.SaveChangesAsync();
        return new World(org.Id, owner.Id, lake.Id, own.Id);
    }

    private async Task SeedShowcaseAsync(World world, params string[] flags)
    {
        await using var db = NewDb();
        var service = Service(db, flags);
        foreach (var segment in DemoShowcaseCatalog.GuestSegments)
            await service.CreateGuestSegmentAsync(world.OrgId, segment, CancellationToken.None);
        foreach (var campaign in DemoShowcaseCatalog.Campaigns)
            await service.CreateCampaignAsync(world.OrgId, campaign, CancellationToken.None);
        foreach (var asset in DemoShowcaseCatalog.MarketingStudioAssets)
            await service.CreateMarketingAssetAsync(world.OrgId, world.OwnerId, asset, CancellationToken.None);
    }

    private async Task RemoveAsync(World world)
    {
        await using var db = NewDb();
        await Service(db).RemoveShowcaseMarketingAsync(world.OrgId, CancellationToken.None);
    }

    private sealed record HostRows(
        Guid HostSegment,
        Guid HostCampaign,
        Guid OrgWideCampaign,
        Guid NewsletterSegment,
        Guid ShowcaseSegment,
        Guid HostAsset,
        Guid HouseAsset,
        Guid HouseCampaign,
        Guid ApprovalItem,
        Guid Todo);

    // What a demo host may have done on the showcase: sent, submitted and edited it, made its own group and campaigns, planned the newsletter.
    private async Task<HostRows> TryTheShowcaseAsync(World world)
    {
        await using var db = NewDb();
        var markers = await db.TestDataMarkers.IgnoreQueryFilters().Where(m => m.OrgId == world.OrgId).ToListAsync();
        Guid Showcase(string type, string key) => markers.Single(m => m.EntityType == type && m.TemplateKey == key).EntityId;
        var showcaseSegment = Showcase(TestDataEntities.GuestSegment, "ospiti-fedeli");
        var sent = Showcase(TestDataEntities.Campaign, "inviata");
        var draft = Showcase(TestDataEntities.Campaign, "bozza");
        var emailId = Showcase(TestDataEntities.MarketingAsset, "email-autunno");
        var email = await db.MarketingAssets.IgnoreQueryFilters().SingleAsync(a => a.Id == emailId);

        db.CampaignDeliveries.Add(Delivery(world.OrgId, sent));
        var item = new ApprovalQueueItem
        {
            OrgId = world.OrgId,
            ItemType = ApprovalItemTypes.Campaign,
            ItemId = draft,
            ContentText = "Offerta TEST",
            Status = ApprovalStatus.Pending,
            CreatedAt = At,
            ExpiresAt = At.AddDays(7),
            PropertyId = world.ShowcaseHouse,
            OriginAction = ApprovalOriginActions.ApproveCampaign,
            OriginActionStatus = ApprovalOriginActionStatus.Pending,
        };
        var todo = new InternalActivity
        {
            OrgId = world.OrgId,
            ActivityType = "MessageToApprove",
            ScheduledAt = At,
            EntityType = ApprovalAlertDelivery.TodoEntityType,
            EntityId = item.Id,
        };
        item.ActivityId = todo.Id;
        db.AddRange(item, todo);
        db.MarketingAssetRevisions.Add(MarketingStudio.NewRevision(email, MarketingStudio.RevisionSources.Manual, null, world.OwnerId, At));

        var hostSegment = new GuestSegment { OrgId = world.OrgId, Name = "Del host", ConditionJson = """{"Version":"1.0","Groups":[]}""" };
        var newsletterSegment = new GuestSegment { OrgId = world.OrgId, Name = "Newsletter (DEMO)", ConditionJson = """{"Version":"1.0","Groups":[]}""" };
        db.GuestSegments.AddRange(hostSegment, newsletterSegment);
        db.TestDataMarkers.Add(Marker(world.OrgId, TestDataEntities.GuestSegment, newsletterSegment.Id, "newsletter"));
        db.MarketingStudioSettings.Add(new MarketingStudioSettings
        {
            OrgId = world.OrgId,
            NewsletterJson = JsonSerializer.Serialize(new NewsletterPlan(newsletterSegment.Id, world.HostHouse), MarketingStudio.Json),
        });
        var hostCampaign = HostCampaign(world.OrgId, hostSegment.Id, world.HostHouse);
        var orgWide = HostCampaign(world.OrgId, showcaseSegment, null);
        var houseCampaign = HostCampaign(world.OrgId, hostSegment.Id, world.ShowcaseHouse);
        db.Campaigns.AddRange(hostCampaign, orgWide, houseCampaign);
        db.CampaignDeliveries.AddRange(Delivery(world.OrgId, houseCampaign.Id), Delivery(world.OrgId, hostCampaign.Id));

        var hostAsset = HostAsset(world.OrgId, world.HostHouse, hostSegment.Id);
        var houseAsset = HostAsset(world.OrgId, world.ShowcaseHouse, null);
        houseAsset.DismissedAt = At;
        db.MarketingAssets.AddRange(hostAsset, houseAsset);
        db.MarketingAssetRevisions.AddRange(
            MarketingStudio.NewRevision(hostAsset, MarketingStudio.RevisionSources.Manual, null, world.OwnerId, At),
            MarketingStudio.NewRevision(houseAsset, MarketingStudio.RevisionSources.Manual, null, world.OwnerId, At));
        await db.SaveChangesAsync();
        return new HostRows(hostSegment.Id, hostCampaign.Id, orgWide.Id, newsletterSegment.Id, showcaseSegment, hostAsset.Id, houseAsset.Id,
            houseCampaign.Id, item.Id, todo.Id);
    }

    [PostgresFact]
    public async Task Removal_DeletesTheShowcaseAndWhatHangsOnIt_KeepsTheHostRows_AndCanBeRepeated()
    {
        var world = await HousesAsync("auth0|demo-mkt-a");
        var other = await HousesAsync("auth0|demo-mkt-b");
        await SeedShowcaseAsync(world, SocialOn);
        await SeedShowcaseAsync(other, SocialOn);
        var rows = await TryTheShowcaseAsync(world);
        var otherRows = await TryTheShowcaseAsync(other);
        var otherCounts = await CountsAsync(other.OrgId);

        await RemoveAsync(world);
        await RemoveAsync(world);

        await using var db = NewDb();
        var orgId = world.OrgId;
        Assert.Equal([rows.HostAsset], await db.MarketingAssets.IgnoreQueryFilters().Where(a => a.OrgId == orgId).Select(a => a.Id).ToListAsync());
        Assert.Equal([rows.HostAsset], await db.MarketingAssetRevisions.IgnoreQueryFilters().Where(r => r.OrgId == orgId).Select(r => r.AssetId).ToListAsync());
        Assert.Empty(await db.MarketingSocialPosts.IgnoreQueryFilters().Where(p => p.OrgId == orgId).ToListAsync());
        Assert.Equal(
            new[] { rows.HostCampaign, rows.OrgWideCampaign }.Order(),
            (await db.Campaigns.IgnoreQueryFilters().Where(c => c.OrgId == orgId).Select(c => c.Id).ToListAsync()).Order());
        Assert.Equal([rows.HostCampaign], await db.CampaignDeliveries.IgnoreQueryFilters().Where(d => d.OrgId == orgId).Select(d => d.CampaignId).ToListAsync());
        Assert.False(await db.ApprovalQueueItems.IgnoreQueryFilters().AnyAsync(i => i.Id == rows.ApprovalItem));
        Assert.False(await db.InternalActivities.IgnoreQueryFilters().AnyAsync(a => a.Id == rows.Todo));
        Assert.Equal(
            new[] { rows.HostSegment, rows.NewsletterSegment, rows.ShowcaseSegment }.Order(),
            (await db.GuestSegments.IgnoreQueryFilters().Where(s => s.OrgId == orgId).Select(s => s.Id).ToListAsync()).Order());
        Assert.Empty(await db.TestDataMarkers.IgnoreQueryFilters().Where(m => m.OrgId == orgId && MarketingTypes.Contains(m.EntityType)).ToListAsync());
        Assert.True(await db.TestDataMarkers.IgnoreQueryFilters().AnyAsync(m => m.OrgId == orgId && m.EntityType == TestDataEntities.Property));

        Assert.Equal(otherCounts, await CountsAsync(other.OrgId));
        Assert.True(await db.ApprovalQueueItems.IgnoreQueryFilters().AnyAsync(i => i.Id == otherRows.ApprovalItem));
        Assert.True(await db.InternalActivities.IgnoreQueryFilters().AnyAsync(a => a.Id == otherRows.Todo));
    }

    [PostgresFact]
    public async Task ShowcaseGroupNoLongerUsed_IsDeletedByTheNextRemoval()
    {
        var world = await HousesAsync("auth0|demo-mkt-c");
        await SeedShowcaseAsync(world);

        await RemoveAsync(world);

        await using var db = NewDb();
        Assert.Empty(await db.GuestSegments.IgnoreQueryFilters().Where(s => s.OrgId == world.OrgId).ToListAsync());
        Assert.Empty(await db.Campaigns.IgnoreQueryFilters().Where(c => c.OrgId == world.OrgId).ToListAsync());
        Assert.Empty(await db.MarketingAssets.IgnoreQueryFilters().Where(a => a.OrgId == world.OrgId).ToListAsync());
    }

    [PostgresFact]
    public async Task ResetThenSeedAgain_DoesNotHitThePendingPostIndex()
    {
        var world = await HousesAsync("auth0|demo-mkt-d");
        await SeedShowcaseAsync(world, SocialOn);
        await RemoveAsync(world);
        await SeedShowcaseAsync(world, SocialOn);
        await RemoveAsync(world);
        await SeedShowcaseAsync(world, SocialOn);

        await using var db = NewDb();
        var socialAssets = await db.MarketingAssets.IgnoreQueryFilters()
            .Where(a => a.OrgId == world.OrgId && a.PropertyId != null && (a.Channel == "facebook" || a.Channel == "instagram" || a.Channel == "linkedin"))
            .Select(a => a.Id)
            .ToListAsync();
        var posts = await db.MarketingSocialPosts.IgnoreQueryFilters().Where(p => p.OrgId == world.OrgId).ToListAsync();
        Assert.Equal(DemoShowcaseCatalog.MarketingStudioAssets.Count(a => a.Post is not null), socialAssets.Count);
        Assert.Equal(socialAssets.Order(), posts.Select(p => p.AssetId).Order());
        Assert.All(posts, p => Assert.Equal(SocialPostStatus.Scheduled, p.Status));
        Assert.Single(await db.GuestSegments.IgnoreQueryFilters().Where(s => s.OrgId == world.OrgId).ToListAsync());
        Assert.Equal(ShowcaseCampaignCount, await db.Campaigns.IgnoreQueryFilters().CountAsync(c => c.OrgId == world.OrgId));
    }

    // A reset that cannot delete the houses must leave the host's campaigns and content on them, and the showcase with them: the lease is caught
    // before any removal, any other row the houses cannot lose only when they are deleted.
    [PostgresTheory]
    [InlineData("lease", "auth0|demo-mkt-e")]
    [InlineData("owner-charge", "auth0|demo-mkt-f")]
    public async Task BlockedReset_KeepsTheHostRowsOnTheShowcaseHouses(string blocker, string ownerId)
    {
        var world = await HousesAsync(ownerId);
        await SeedShowcaseAsync(world, SocialOn);
        var rows = await TryTheShowcaseAsync(world);
        await using (var db = NewDb())
        {
            db.DemoEnvironmentSettings.Add(new DemoEnvironmentSetting { Enabled = true, TemplateVersion = DemoShowcaseCatalog.Version, UpdatedAt = At });
            if (blocker == "lease")
            {
                db.LeaseContracts.Add(new LeaseContract
                {
                    OrgId = world.OrgId,
                    PropertyId = world.ShowcaseHouse,
                    Status = LeaseStatus.Draft,
                    MonthlyRent = 650m,
                    StartDate = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    EndDate = new DateTime(2030, 12, 31, 0, 0, 0, DateTimeKind.Utc),
                });
            }
            else
            {
                db.OwnerCharges.Add(new OwnerCharge
                {
                    OrgId = world.OrgId,
                    PropertyId = world.ShowcaseHouse,
                    Kind = OwnerChargeKind.Expense,
                    Recurrence = OwnerChargeRecurrence.OneTime,
                    Description = "Spesa TEST",
                    Amount = 10m,
                    Currency = "EUR",
                    EffectiveFrom = new DateOnly(2026, 11, 1),
                    CreatedAt = At,
                });
            }

            await db.SaveChangesAsync();
        }

        var before = await CountsAsync(world.OrgId);

        await using (var db = NewDb())
        {
            var error = await Assert.ThrowsAsync<DomainRuleException>(() =>
                Service(db, SocialOn).ResetAsync(world.OrgId, DemoShowcaseCatalog.ResetConfirmation, removeUnpublished: false, world.OwnerId));
            Assert.Equal("demo_reset_blocked", error.Code);
        }

        Assert.Equal(before, await CountsAsync(world.OrgId));
        await using var check = NewDb();
        Assert.True(await check.Campaigns.IgnoreQueryFilters().AnyAsync(c => c.Id == rows.HouseCampaign));
        Assert.True(await check.MarketingAssets.IgnoreQueryFilters().AnyAsync(a => a.Id == rows.HouseAsset));
        Assert.True(await check.ApprovalQueueItems.IgnoreQueryFilters().AnyAsync(i => i.Id == rows.ApprovalItem));
        Assert.True(await check.Properties.IgnoreQueryFilters().AnyAsync(p => p.Id == world.ShowcaseHouse));
    }

    [PostgresFact]
    public async Task Reset_RemovesTheHostRowsOnTheOldHouses_KeepsTheOthers_AndSeedsTheShowcaseAgain()
    {
        var world = await HousesAsync("auth0|demo-mkt-g");
        await SeedShowcaseAsync(world, SocialOn);
        var rows = await TryTheShowcaseAsync(world);
        await using (var db = NewDb())
        {
            db.DemoEnvironmentSettings.Add(new DemoEnvironmentSetting { Enabled = true, TemplateVersion = DemoShowcaseCatalog.Version, UpdatedAt = At });
            await db.SaveChangesAsync();
        }

        await using (var db = NewDb())
            await Service(db, SocialOn).ResetAsync(world.OrgId, DemoShowcaseCatalog.ResetConfirmation, removeUnpublished: false, world.OwnerId);

        await using var check = NewDb();
        Assert.False(await check.Properties.IgnoreQueryFilters().AnyAsync(p => p.Id == world.ShowcaseHouse));
        Assert.False(await check.Campaigns.IgnoreQueryFilters().AnyAsync(c => c.Id == rows.HouseCampaign));
        Assert.False(await check.MarketingAssets.IgnoreQueryFilters().AnyAsync(a => a.Id == rows.HouseAsset));
        Assert.True(await check.Campaigns.IgnoreQueryFilters().AnyAsync(c => c.Id == rows.HostCampaign));
        Assert.True(await check.MarketingAssets.IgnoreQueryFilters().AnyAsync(a => a.Id == rows.HostAsset));
        Assert.Equal(
            ShowcaseCampaignCount,
            await check.TestDataMarkers.IgnoreQueryFilters().CountAsync(m => m.OrgId == world.OrgId && m.EntityType == TestDataEntities.Campaign));
    }

    // The catalog's campaigns, and one for every studio e-mail it submits for approval.
    private static int ShowcaseCampaignCount =>
        DemoShowcaseCatalog.Campaigns.Count + DemoShowcaseCatalog.MarketingStudioAssets.Count(a => a.SubmittedForApproval);

    private async Task<(int, int, int, int, int, int, int, int, int)> CountsAsync(Guid orgId)
    {
        await using var db = NewDb();
        return (
            await db.GuestSegments.IgnoreQueryFilters().CountAsync(x => x.OrgId == orgId),
            await db.Campaigns.IgnoreQueryFilters().CountAsync(x => x.OrgId == orgId),
            await db.CampaignDeliveries.IgnoreQueryFilters().CountAsync(x => x.OrgId == orgId),
            await db.MarketingAssets.IgnoreQueryFilters().CountAsync(x => x.OrgId == orgId),
            await db.MarketingAssetRevisions.IgnoreQueryFilters().CountAsync(x => x.OrgId == orgId),
            await db.MarketingSocialPosts.IgnoreQueryFilters().CountAsync(x => x.OrgId == orgId),
            await db.ApprovalQueueItems.IgnoreQueryFilters().CountAsync(x => x.OrgId == orgId),
            await db.InternalActivities.IgnoreQueryFilters().CountAsync(x => x.OrgId == orgId),
            await db.TestDataMarkers.IgnoreQueryFilters().CountAsync(x => x.OrgId == orgId));
    }

    private static Campaign HostCampaign(Guid orgId, Guid segmentId, Guid? propertyId) => new()
    {
        OrgId = orgId,
        SegmentId = segmentId,
        PropertyId = propertyId,
        Subject = "Campagna del host",
        Body = "<p>Ciao</p>",
        Status = CampaignStatus.Sent,
        SentAt = At,
        CreatedAt = At,
    };

    private static CampaignDelivery Delivery(Guid orgId, Guid campaignId) => new()
    {
        OrgId = orgId,
        CampaignId = campaignId,
        ProfileId = Guid.NewGuid(),
        ContactId = Guid.NewGuid(),
        Month = 202611,
        Slot = 1,
        Status = "Sent",
        CreatedAt = At,
    };

    private static MarketingAsset HostAsset(Guid orgId, Guid propertyId, Guid? segmentId) => new()
    {
        OrgId = orgId,
        PropertyId = propertyId,
        SegmentId = segmentId,
        Channel = "email",
        Subject = "Contenuto del host",
        Body = "Testo",
        CreatedAt = At,
    };

    private static TestDataMarker Marker(Guid orgId, string entityType, Guid entityId, string templateKey) => new()
    {
        OrgId = orgId,
        EntityType = entityType,
        EntityId = entityId,
        Origin = TestDataOrigins.Showcase,
        TemplateKey = templateKey,
    };
}
