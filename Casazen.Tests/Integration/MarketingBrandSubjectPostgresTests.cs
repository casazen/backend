using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Marketing;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public class MarketingBrandSubjectPostgresTests
{
    private static readonly string[] Flags = [FeatureFlags.MarketingContentStudio, FeatureFlags.MarketingAllHomes, FeatureFlags.MarketingCampaignViewer];

    private sealed record Rows(Guid OrgId, Guid PropertyId, Guid SegmentId);

    private static async Task<Rows> SeedAsync(PostgresTestDatabase database)
    {
        await using var db = database.CreateContext();
        var org = new OrgEntity
        {
            Name = "Host",
            DisplayName = "Borgo Antico",
            Slug = "borgo-" + Guid.NewGuid().ToString("N")[..6],
            HeroImageUrl = MarketingBrandSubjectTests.Hero,
        };
        var property = new Property
        {
            OrgId = org.Id,
            OwnerId = "host",
            Name = "Villa Aurora",
            City = "Lucca",
            Country = "IT",
            PhotoUrls = [MarketingBrandSubjectTests.SeaPhoto],
        };
        var segment = new GuestSegment { OrgId = org.Id, Name = "Ospiti fedeli", ConditionJson = "{}" };
        db.AddRange(org, property, segment, new MarketingStudioSettings
        {
            OrgId = org.Id,
            Voice = "Caldo e diretto",
            PropertyNotesJson = JsonSerializer.Serialize(new Dictionary<Guid, string> { [property.Id] = MarketingBrandSubjectTests.HomeNote }),
        });
        await db.SaveChangesAsync();
        return new Rows(org.Id, property.Id, segment.Id);
    }

    [PostgresFact]
    public async Task ANoHomeContent_IsStoredAsBrand_AndReadBackAsTheBrandByEveryLaterStep()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var rows = await SeedAsync(database);
        var sent = new List<AiRequest>();
        var ai = MarketingBrandSubjectTests.RecordingAi(sent, MarketingBrandSubjectTests.EmailCopy, MarketingBrandSubjectTests.EmailCopy).Object;
        var scope = new HostScope(rows.OrgId);

        Guid assetId;
        await using (var db = database.CreateContext())
        {
            var studio = MarketingBrandSubjectTests.Studio(db, ai, Flags);
            var asset = await studio.GenerateAsync(scope,
                new StudioBrief(null, rows.SegmentId, "email", "Festa del borgo sabato in piazza", SubjectKind: MarketingSubjectKinds.Brand), default);
            assetId = asset.Id;
        }

        await using (var db = database.CreateContext())
        {
            var stored = await db.MarketingAssets.AsNoTracking().SingleAsync(a => a.Id == assetId);
            Assert.Equal((MarketingSubjectKinds.Brand, (Guid?)null, false), (stored.SubjectKind, stored.PropertyId, stored.ExternalDestination));
            Assert.StartsWith(MarketingBrandSubjectTests.PublicSite, stored.Destination);
            Assert.Equal([MarketingBrandSubjectTests.Hero], MarketingStudio.CreativeOf(stored).Media);

            var studio = MarketingBrandSubjectTests.Studio(db, ai, Flags);
            await studio.RefineAsync(scope, assetId, new RefineRequest("Più breve"), "host", default);
            var campaignId = await studio.DraftAsync(scope, assetId, null, default, "host");
            var campaign = await db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == campaignId);
            Assert.Null(campaign.PropertyId);
            Assert.Contains("Visita il nostro sito", campaign.Body);
            Assert.DoesNotContain(MarketingBrandSubjectTests.SeaPhoto, campaign.Body);
        }

        Assert.Equal(2, sent.Count);
        Assert.All(sent, request =>
        {
            Assert.Contains("\"brand\"", request.Prompt);
            Assert.DoesNotContain("\"portfolio\"", request.Prompt);
            Assert.DoesNotContain("Villa Aurora", request.Prompt);
            Assert.DoesNotContain(MarketingBrandSubjectTests.HomeNote, request.Prompt);
            Assert.Contains("never describe or promote a specific home", request.SystemPrompt);
        });
    }

    [PostgresFact]
    public async Task ANoHomeContent_NeedsTheFlagAndTheWholeOrg()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var rows = await SeedAsync(database);
        var brief = new StudioBrief(null, rows.SegmentId, "email", "Festa del borgo", SubjectKind: MarketingSubjectKinds.Brand);
        await using var db = database.CreateContext();

        var flagOff = await Assert.ThrowsAsync<DomainRuleException>(() =>
            MarketingBrandSubjectTests.Studio(db, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio).GenerateAsync(new HostScope(rows.OrgId), brief, default));
        var narrow = await Assert.ThrowsAsync<DomainForbiddenException>(() =>
            MarketingBrandSubjectTests.Studio(db, Mock.Of<IAiProvider>(), Flags).GenerateAsync(new HostScope(rows.OrgId, OwnerId: "host"), brief, default));

        Assert.Equal("property_not_found", flagOff.Code);
        Assert.Equal(MarketingScope.OrgWideOnly, narrow.Code);
        Assert.False(await db.MarketingAssets.AnyAsync(a => a.OrgId == rows.OrgId));
    }
}
