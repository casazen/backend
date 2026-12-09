using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Marketing;
using Microsoft.EntityFrameworkCore;
using Moq;
using Npgsql;
using Xunit;

namespace Casazen.Tests.Integration;

public class MarketingStudioDraftConcurrencyPostgresTests
{
    [PostgresFact]
    public async Task DraftAsync_AnotherSaveTakesTheSameRevisionNumberFirst_IsTheConflictAndWritesNothing()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var (orgId, assetId) = await SeedAsync(database);

        // The other save has written revision 2 of the content and not committed: this save reads revision 1, writes revision 2 too and waits
        // on the unique index. When the other one commits, PostgreSQL refuses this one on that index.
        await using var rival = database.CreateContext();
        await using var transaction = await rival.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        rival.MarketingAssetRevisions.Add(new MarketingAssetRevision
        {
            OrgId = orgId,
            AssetId = assetId,
            Number = 2,
            Source = MarketingStudio.RevisionSources.Manual,
            Subject = "Oggetto dell'altra scheda",
            CreatedBy = "collega",
            CreatedAt = DateTime.UtcNow,
        });
        await rival.SaveChangesAsync();

        var drafting = Task.Run(async () =>
        {
            await using var db = database.CreateContext();
            var studio = MarketingContentStudioTests.Studio(db, Mock.Of<IAiProvider>(), FeatureFlags.MarketingContentStudio);
            return await studio.DraftAsync(new HostScope(orgId), assetId, new StudioEdit("Oggetto nuovo", "Testo riscritto"), default, "host");
        });
        await WaitForALockWaitAsync(database, drafting);
        await transaction.CommitAsync();

        var conflict = await Assert.ThrowsAsync<DomainConflictException>(() => drafting);
        Assert.Equal("marketing_asset_changed", conflict.Code);
        await using var verify = database.CreateContext();
        Assert.False(await verify.Campaigns.AnyAsync(c => c.OrgId == orgId));
        var asset = await verify.MarketingAssets.AsNoTracking().SingleAsync(a => a.Id == assetId);
        Assert.Equal((1, (Guid?)null, "Autunno in villa"), (asset.Revision, asset.CampaignId, asset.Subject));
    }

    private static async Task<(Guid OrgId, Guid AssetId)> SeedAsync(PostgresTestDatabase database)
    {
        await using var db = database.CreateContext();
        var org = new OrgEntity { Name = "Host", Slug = "host-" + Guid.NewGuid().ToString("N")[..6] };
        var property = new Property { OrgId = org.Id, OwnerId = "host", Name = "Villa Aurora", City = "Lucca", Country = "IT" };
        var segment = new GuestSegment { OrgId = org.Id, Name = "Ospiti fedeli", ConditionJson = "{}" };
        var asset = new MarketingAsset
        {
            OrgId = org.Id,
            PropertyId = property.Id,
            SegmentId = segment.Id,
            Channel = "email",
            Subject = "Autunno in villa",
            Body = "Vendemmia, camino acceso e cene lente.",
            Revision = 1,
        };
        db.AddRange(org, property, segment, asset, new MarketingAssetRevision
        {
            OrgId = org.Id,
            AssetId = asset.Id,
            Number = 1,
            Source = MarketingStudio.RevisionSources.Manual,
            Subject = asset.Subject,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return (org.Id, asset.Id);
    }

    private static async Task WaitForALockWaitAsync(PostgresTestDatabase database, Task drafting)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline && !drafting.IsCompleted)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'";
            if ((long)(await command.ExecuteScalarAsync())! > 0)
                return;
            await Task.Delay(50);
        }

        if (drafting.IsCompleted)
            await drafting;
        throw new TimeoutException("The draft never waited on the other save's revision.");
    }
}
