using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Demo;

public class DemoRoutineResetPostgresTests : IAsyncLifetime
{
    private PostgresTestDatabase? _database;

    public async Task InitializeAsync() => _database = await PostgresTestDatabase.CreateMigratedAsync("demoroutinereset");

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    [PostgresFact]
    public async Task ResetOfTheRoutines_TakesTheirFlowsAway_AndLeavesTheRealOnes()
    {
        var (org, _) = await new OrgInvitationTestKit(() => _database!.CreateContext()).SeedOwnerOrgAsync();
        await using (var db = NewDb())
        {
            var (demo, real) = (NewRoutine(org.Id, "Demo TEST"), NewRoutine(org.Id, "Vera"));
            db.Routines.AddRange(demo, real);
            await db.SaveChangesAsync();
            db.AgentFlows.AddRange(NewFlow(demo), NewFlow(real));
            db.TestDataMarkers.Add(new TestDataMarker
            {
                OrgId = org.Id,
                EntityType = TestDataEntities.Routine,
                EntityId = demo.Id,
                Origin = TestDataOrigins.Showcase,
                TemplateKey = "routine-test",
            });
            await db.SaveChangesAsync();
        }

        await using (var db = NewDb())
            await Service(db).RemoveShowcaseRoutinesAsync(org.Id, CancellationToken.None);

        await using (var db = NewDb())
        {
            Assert.Equal(["Vera"], await db.Routines.IgnoreQueryFilters().Where(r => r.OrgId == org.Id).Select(r => r.Name).ToListAsync());
            Assert.Equal(["Vera"], await db.AgentFlows.IgnoreQueryFilters().Where(f => f.OrgId == org.Id).Select(f => f.Name).ToListAsync());
        }
    }

    private static Routine NewRoutine(Guid orgId, string name) => new()
    {
        OrgId = orgId,
        Name = name,
        EventType = RoutineEventType.BookingModified,
        EventConfig = "{}",
        ConditionJson = "{}",
        ActionsJson = "[]",
    };

    private static AgentFlow NewFlow(Routine routine) => new()
    {
        OrgId = routine.OrgId,
        Name = routine.Name,
        NormalizedName = AgentFlow.NormalizeName(routine.Name),
        RoutineId = routine.Id,
        Status = AgentFlowStatus.Paused,
    };

    private AppDbContext NewDb() => new(_database!.CreateOptions(), tenantContext: null, TestDataProtection.Shared);

    private static DemoEnvironmentService Service(AppDbContext db) => new(
        db,
        Mock.Of<IFileStorage>(),
        Mock.Of<IPropertyComplianceStatusService>(),
        Options.Create(new ComplianceOptions()),
        Mock.Of<IDemoEnvironmentGate>(),
        NullLogger<DemoEnvironmentService>.Instance,
        TimeProvider.System,
        Mock.Of<IServiceScopeFactory>(),
        Mock.Of<ICrmContactIndex>(),
        Mock.Of<IFeatureFlags>(),
        Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Development));
}
