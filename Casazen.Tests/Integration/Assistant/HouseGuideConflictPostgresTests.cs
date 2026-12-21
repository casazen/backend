using Casazen.Core.Assistant;
using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Assistant;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration;

public class HouseGuideConflictPostgresTests
{
    private const string User = "auth0|host";

    [PostgresFact]
    public async Task ResolveConflictAsync_KeepingTheListing_RewritesTheTimeOfTheGuide_AndTheConflictIsGone()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync("assistantguide");
        await using var db = database.CreateContext();
        var world = await HostScopeScenario.SeedAsync(db);
        var property = await db.Properties.SingleAsync(p => p.Id == world.Granted.Id);
        property.CheckInFrom = new TimeOnly(15, 0);
        property.CheckInTo = new TimeOnly(20, 0);
        property.GuestHouseGuideJson = AssistantTestKit.Guides.Protect(property.Id, new GuestHouseGuide { CheckInHours = "Arrivo dalle 14:00 alle 20:00" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var knowledge = AssistantTestKit.Knowledge(db, flags: new TestFeatureFlags(FeatureFlags.MessageAssistant, FeatureFlags.AssistantHouseGuideKnowledge));

        var left = await knowledge.ResolveConflictAsync(world.OrgId, property.Id, KnowledgeConflicts.CheckInTime, KnowledgeSide.Listing, User);

        Assert.Empty(left);
        await using var check = database.CreateContext();
        var json = await check.Properties.Where(p => p.Id == property.Id).Select(p => p.GuestHouseGuideJson).SingleAsync();
        Assert.Equal("Arrivo dalle 15:00 alle 20:00", AssistantTestKit.Guides.Read(property.Id, json).CheckInHours);
        Assert.Equal(new TimeOnly(15, 0), (await check.Properties.SingleAsync(p => p.Id == property.Id)).CheckInFrom);
    }
}
