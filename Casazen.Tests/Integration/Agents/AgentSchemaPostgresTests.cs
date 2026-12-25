using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Exceptions;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public class AgentSchemaPostgresTests(CasazenWebApplicationFactory factory) : IClassFixture<CasazenWebApplicationFactory>
{
    private const string Before = "20261224130000_AddRoss1000DayCapacities";
    private const string BeforeTheConsents = "20261225042136_AddAgentObservability";

    // What the staff looks at: it says nothing of an organization, so it has no column for it.
    private static readonly Type[] OfThePlatform = [typeof(AgentAlert), typeof(AgentEvaluation), typeof(AgentEvaluationResult)];

    private static IEnumerable<IEntityType> TablesOfTheOrgs(AppDbContext db) =>
        db.Model.GetEntityTypes().Where(type => type.ClrType.Namespace == typeof(AgentFlow).Namespace && !OfThePlatform.Contains(type.ClrType));

    private static AgentFlow Flow(Guid orgId, string name = "Pulizie") => new()
    {
        OrgId = orgId,
        Name = name,
        NormalizedName = AgentFlow.NormalizeName(name),
        CreatedByUserId = "auth0|test",
        OwnerUserId = "auth0|test",
        ActiveVersion = 1,
        LastVersion = 1,
        Status = AgentFlowStatus.Active,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    private static AgentFlowVersion Version(AgentFlow flow) => new()
    {
        OrgId = flow.OrgId,
        FlowId = flow.Id,
        Number = 1,
        Schema = 2,
        Goal = "Case pulite",
        DefinitionJson = """{"schema":2}""",
        Author = AgentVersionAuthor.Person,
        Reason = "Prima versione",
        CreatedAt = DateTime.UtcNow,
    };

    private static AgentRun Run(AgentFlow flow, AgentFlowVersion version, string triggerKey = "event-1", AgentRunStatus status = AgentRunStatus.Running) => new()
    {
        OrgId = flow.OrgId,
        FlowId = flow.Id,
        FlowVersionId = version.Id,
        FlowVersionNumber = 1,
        SubjectType = "booking",
        SubjectId = Guid.NewGuid(),
        TriggerKey = triggerKey,
        Status = status,
        OwnerUserId = "auth0|test",
        StartedAt = DateTime.UtcNow,
        Deadline = DateTime.UtcNow.AddDays(1),
        StateJson = """{"nota":"ospite Rossi"}""",
    };

    private async Task<(Guid OrgId, AgentFlow Flow, AgentFlowVersion Version)> SeedAsync()
    {
        var orgId = Guid.NewGuid();
        var flow = Flow(orgId);
        var version = Version(flow);
        await factory.WithDbAsync(async db =>
        {
            db.Orgs.Add(new Casazen.Core.Entities.Org { Id = orgId, Name = $"Org {orgId:N}", Slug = $"agents-{orgId:N}" });
            await db.SaveChangesAsync();
            db.AddRange(flow, version);
            await db.SaveChangesAsync();
        });
        return (orgId, flow, version);
    }

    [PostgresFact]
    public async Task Migration_GoesBackAndForth()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var migrator = db.GetInfrastructure().GetRequiredService<IMigrator>();

        await migrator.MigrateAsync(Before);
        await using (var command = new NpgsqlConnection(database.ConnectionString))
        {
            await command.OpenAsync();
            await using var count = new NpgsqlCommand("SELECT count(*) FROM information_schema.tables WHERE table_name LIKE 'Agent%' OR table_name LIKE 'Portal%'", command);
            Assert.Equal(0L, await count.ExecuteScalarAsync());
        }

        await migrator.MigrateAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await db.AgentRuns.IgnoreQueryFilters().CountAsync());
    }

    [PostgresFact]
    public async Task ConsentsInForce_EnterTheRegisterWithTheMigration()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var migrator = db.GetInfrastructure().GetRequiredService<IMigrator>();
        await migrator.MigrateAsync(BeforeTheConsents);

        var org = new Casazen.Core.Entities.Org { Name = "Agenzia TEST", Slug = "agenzia-test" };
        var given = new DateTime(2026, 12, 24, 18, 30, 0, DateTimeKind.Utc);
        PortalConnection Site(PortalAccessKind kind, string? holder, string? version) => new()
        {
            OrgId = org.Id,
            PortalKey = "portale-test",
            Label = "Portale TEST",
            AccessKind = kind,
            HolderUserId = holder,
            CreatedByUserId = "auth0|creator",
            CreatedAt = given,
            UpdatedAt = given,
            ConsentAt = version is null ? null : given,
            ConsentTextVersion = version,
        };

        var (spid, codes) = (Site(PortalAccessKind.SpidAutomatic, "auth0|holder", PortalConsent.SpidVersion), Site(PortalAccessKind.OtpEmail, null, PortalConsent.CodesVersion));
        db.Add(org);
        db.AddRange(spid, codes, Site(PortalAccessKind.Password, "auth0|holder", null));
        await db.SaveChangesAsync();

        await migrator.MigrateAsync();

        var register = await db.PortalConsentRecords.IgnoreQueryFilters().AsNoTracking().OrderBy(row => row.UserId).ToListAsync();
        Assert.Equal(
            [
                (codes.Id, org.Id, "auth0|creator", PortalAccessKind.OtpEmail, PortalConsentAct.Given, PortalConsent.CodesVersion, given),
                (spid.Id, org.Id, "auth0|holder", PortalAccessKind.SpidAutomatic, PortalConsentAct.Given, PortalConsent.SpidVersion, given),
            ],
            register.Select(row => (row.ConnectionId, row.OrgId, row.UserId, row.AccessKind, row.Act, row.TextVersion, row.At)));
    }

    [PostgresFact]
    public async Task FreeTexts_AreNotReadableInTheDatabase()
    {
        var (_, flow, version) = await SeedAsync();
        var run = Run(flow, version);
        await factory.WithDbAsync(async db =>
        {
            db.Add(run);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var stored = await db.Database.SqlQuery<string>($"SELECT \"StateEncrypted\" AS \"Value\" FROM \"AgentRuns\" WHERE \"Id\" = {run.Id}").SingleAsync();
            var goal = await db.Database.SqlQuery<string>($"SELECT \"GoalEncrypted\" AS \"Value\" FROM \"AgentFlowVersions\" WHERE \"Id\" = {version.Id}").SingleAsync();
            Assert.DoesNotContain("Rossi", stored, StringComparison.Ordinal);
            Assert.DoesNotContain("pulite", goal, StringComparison.Ordinal);
            Assert.Contains("Rossi", (await db.AgentRuns.IgnoreQueryFilters().AsNoTracking().SingleAsync(r => r.Id == run.Id)).StateJson, StringComparison.Ordinal);
        });
    }

    [PostgresFact]
    public async Task SavedVersion_CannotBeChangedNorRemoved()
    {
        var (_, _, version) = await SeedAsync();
        await factory.WithDbAsync(async db =>
        {
            var saved = await db.AgentFlowVersions.IgnoreQueryFilters().SingleAsync(v => v.Id == version.Id);
            saved.Reason = "Un altro motivo";
            var changed = await Assert.ThrowsAsync<DomainConflictException>(() => db.SaveChangesAsync());
            Assert.Equal("flow_version_immutable", changed.Code);

            db.ChangeTracker.Clear();
            db.Remove(await db.AgentFlowVersions.IgnoreQueryFilters().SingleAsync(v => v.Id == version.Id));
            await Assert.ThrowsAsync<DomainConflictException>(() => db.SaveChangesAsync());
        });
    }

    [PostgresFact]
    public async Task OneActiveRunPerFlowAndSubject_AndOneRunPerTrigger()
    {
        var (_, flow, version) = await SeedAsync();
        var first = Run(flow, version);
        var sameSubject = Run(flow, version, "event-2");
        sameSubject.SubjectId = first.SubjectId;
        var sameTrigger = Run(flow, version);

        await SaveAsync(first);
        Assert.Equal(AgentRun.ActiveSubjectIndexName, await ViolationAsync(sameSubject));
        Assert.Equal(AgentRun.TriggerIndexName, await ViolationAsync(sameTrigger));

        await factory.WithDbAsync(db => db.AgentRuns.IgnoreQueryFilters().Where(r => r.Id == first.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, AgentRunStatus.Done)));
        await SaveAsync(sameSubject);

        Task SaveAsync(AgentRun run) => factory.WithDbAsync(async db =>
        {
            db.Add(run);
            await db.SaveChangesAsync();
        });

        async Task<string?> ViolationAsync(AgentRun run)
        {
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(run));
            return (error.InnerException as PostgresException)?.ConstraintName;
        }
    }

    [PostgresFact]
    public async Task RemovedOrganization_LeavesNothingOfItsAgents()
    {
        var (orgId, flow, version) = await SeedAsync();
        var run = Run(flow, version);
        var connection = new PortalConnection { OrgId = orgId, PortalKey = "istat", Label = "Sito (TEST)", CreatedByUserId = "auth0|test", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        await factory.WithDbAsync(async db =>
        {
            db.AddRange(run, connection);
            await db.SaveChangesAsync();
            db.AddRange(
                new AgentScript { OrgId = orgId, FlowVersionId = version.Id, StepKey = "a", Code = "x", Explanation = "y", Hash = "h", CreatedAt = DateTime.UtcNow },
                new AgentFlowDependency { OrgId = orgId, FlowId = flow.Id, FlowVersionId = version.Id, FunctionName = "cleaning.find_window", FunctionVersion = 1 },
                new AgentStep { OrgId = orgId, RunId = run.Id, Number = 1, StepKey = "a", IdempotencyKey = $"{run.Id:N}:1", StartedAt = DateTime.UtcNow },
                new AgentWait { OrgId = orgId, RunId = run.Id, StepKey = "a", Code = "confirm.step", CreatedAt = DateTime.UtcNow },
                new AgentTokenUsage { OrgId = orgId, Period = new DateOnly(2026, 12, 1), Purpose = "agents", Tokens = 5 },
                new AgentCall { OrgId = orgId, RunId = run.Id, Kind = AgentCallKind.Model, Outcome = AgentStepOutcome.Ok, At = DateTime.UtcNow },
                new PortalAccessLog { OrgId = orgId, ConnectionId = connection.Id, RunId = run.Id, At = DateTime.UtcNow });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            await db.Orgs.Where(o => o.Id == orgId).ExecuteDeleteAsync();

            foreach (var type in TablesOfTheOrgs(db))
            {
                var table = type.GetTableName();
                var rows = await db.Database.SqlQuery<string>($"""SELECT query_to_xml(format('SELECT 1 FROM %I WHERE "OrgId" = %L', {table}, {orgId}), false, true, '')::text AS "Value" """).SingleAsync();
                Assert.True(rows.Length == 0, table);
            }
        });
    }

    [PostgresFact]
    public async Task EveryAgentTable_IsSeenOnlyByItsOrganization()
    {
        var (mine, flow, version) = await SeedAsync();
        var (other, _, _) = await SeedAsync();
        await factory.WithDbAsync(async db =>
        {
            db.Add(Run(flow, version));
            await db.SaveChangesAsync();
        });

        await AsOrgAsync(other, async db =>
        {
            Assert.Empty(await db.AgentRuns.ToListAsync());
            Assert.All(await db.AgentFlows.ToListAsync(), f => Assert.Equal(other, f.OrgId));
        });
        await AsOrgAsync(mine, async db =>
        {
            Assert.Single(await db.AgentRuns.ToListAsync());
            Assert.All(TablesOfTheOrgs(db), type => Assert.True(typeof(ITenantOwned).IsAssignableFrom(type.ClrType), type.ClrType.Name));
            Assert.All(OfThePlatform, type => Assert.Null(db.Model.FindEntityType(type)!.FindProperty(nameof(ITenantOwned.OrgId))));
        });

        async Task AsOrgAsync(Guid orgId, Func<AppDbContext, Task> action)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
            await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        }
    }
}
