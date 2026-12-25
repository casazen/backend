using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Casazen.Tests.Integration.Routines;
using Casazen.Tests.Unit.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

/// <summary>The real pipeline with the routines and the flows on. The switch of the engine can be moved while it runs, as an administrator of the platform does.</summary>
public class AgentRoutineFactory : TodayCardsFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.AgentEngine}"] = "true",
            [$"Features:{FeatureFlags.AgentBuilder}"] = "true",
            [$"Features:{FeatureFlags.HostTaskAutomation}"] = "true",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAiProvider>();
            services.AddSingleton(RoutineRig.SelectAllOperations());
        });
    }

    public void SwitchEngine(bool on) => Services.GetRequiredService<IConfiguration>()[$"Features:{FeatureFlags.AgentEngine}"] = on ? "true" : "false";
}

public abstract class AgentRoutineTestBase(AgentRoutineFactory factory) : IClassFixture<AgentRoutineFactory>
{
    protected const string Reminder = """[{"type":"CreateActivity","config":{"text":"Controlla il soggiorno (TEST)","dueInDays":1}}]""";

    protected AgentRoutineFactory Factory { get; } = factory;

    protected sealed record Workspace(Guid OrgId, string OwnerId, Property Property, Booking Booking);

    protected async Task<Workspace> SeedAsync()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(Factory);
        var property = await Factory.SeedPropertyAsync(ownerId);
        var booking = await Factory.SeedBookingAsync(property, TimeProvider.System.TodayInRome().AddDays(5));
        return new Workspace(orgId, ownerId, property, booking);
    }

    protected async Task<Guid> SeedRoutineAsync(
        Workspace workspace, string name = "Promemoria", string actions = Reminder, RoutineEventType start = RoutineEventType.BookingModified, bool active = true, bool testMode = false)
    {
        var routine = new Routine
        {
            OrgId = workspace.OrgId,
            Name = name,
            EventType = start,
            EventConfig = "{}",
            ConditionJson = "{}",
            ActionsJson = actions,
            Active = active,
            TestMode = testMode,
        };
        await Factory.WithDbAsync(async db =>
        {
            db.Routines.Add(routine);
            await db.SaveChangesAsync();
        });
        return routine.Id;
    }

    protected Task<IReadOnlyList<AgentFlowView>> FlowsAsync(Workspace workspace, string? userId = null) =>
        InFlowsAsync(workspace, flows => flows.ListAsync(workspace.OrgId, userId ?? workspace.OwnerId, new AgentFlowFilter(), CancellationToken.None));

    protected async Task<AgentFlowView> FlowOfAsync(Workspace workspace, Guid routineId) => (await FlowsAsync(workspace)).Single(view => view.Flow.RoutineId == routineId);

    protected Task<T> InFlowsAsync<T>(Workspace workspace, Func<IAgentFlowService, Task<T>> work) =>
        InOrgAsync(workspace.OrgId, services => work(services.GetRequiredService<IAgentFlowService>()));

    protected Task<T> InRunsAsync<T>(Workspace workspace, Func<IAgentRunService, Task<T>> work) =>
        InOrgAsync(workspace.OrgId, services => work(services.GetRequiredService<IAgentRunService>()));

    /// <summary>«Aggiungi un agente»: the routine, and after it a question to a person.</summary>
    protected async Task<AgentFlowView> ExtendAsync(Workspace workspace, Guid routineId, string? userId = null)
    {
        var flow = await FlowOfAsync(workspace, routineId);
        var definition = flow.Definition with
        {
            Steps = [.. flow.Definition.Steps, Parse(ThenAsk).Steps[0] with { After = [flow.Definition.Steps[0].Key] }],
        };
        return await InFlowsAsync(workspace, flows => flows.AddVersionAsync(
            workspace.OrgId, userId ?? workspace.OwnerId, flow.Flow.Id, new AgentVersionDraft(definition, "Aggiungo un passo", flow.Version.Number), CancellationToken.None));
    }

    protected const string ThenAsk = """
        {
          "schema": 2,
          "goal": { "text": "Decide una persona" },
          "steps": [{ "key": "domanda", "kind": "confirm", "message": "Tutto bene?" }]
        }
        """;

    protected static AgentFlowDefinition Parse(string json) => AgentFlowDefinition.Parse(JsonDocument.Parse(json).RootElement);

    protected async Task<Guid> RecordAsync(Workspace workspace, DomainEventType type = DomainEventType.BookingModified) =>
        await InOrgAsync(workspace.OrgId, async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            services.GetRequiredService<IDomainEventRecorder>().Record(
                type, workspace.Booking.Id, new { bookingId = workspace.Booking.Id, propertyId = workspace.Property.Id }, orgId: workspace.OrgId);
            var row = db.ChangeTracker.Entries<OutboxEvent>().Single().Entity;
            await db.SaveChangesAsync();
            return row.Id;
        });

    protected async Task DispatchAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await ActivatorUtilities.CreateInstance<OutboxDispatcherJob>(scope.ServiceProvider).ExecuteAsync(CancellationToken.None);
    }

    protected async Task DeliverAgainAsync(Guid eventId)
    {
        await Factory.WithDbAsync(db => db.OutboxEvents.IgnoreQueryFilters().Where(e => e.Id == eventId).ExecuteUpdateAsync(set => set.SetProperty(e => e.DispatchedAt, (DateTime?)null)));
        await DispatchAsync();
    }

    // Every tick has its own services, as after a restart.
    protected async Task<AgentRun> RunAsync(Workspace workspace, Guid runId)
    {
        for (var tick = 0; tick < 20; tick++)
        {
            if (await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentRunEngine>().TickAsync(runId, CancellationToken.None)) != AgentTickResult.Stepped)
                break;
        }

        return (await RunsOfAsync(workspace)).Single(run => run.Id == runId);
    }

    protected Task<List<AgentRun>> RunsOfAsync(Workspace workspace) => ReadAsync(workspace, db => db.AgentRuns.AsNoTracking().OrderBy(run => run.StartedAt).ToListAsync());

    protected Task<List<RoutineExecution>> ExecutionsAsync(Workspace workspace) =>
        ReadAsync(workspace, db => db.RoutineExecutions.AsNoTracking().OrderBy(e => e.StartedAt).ToListAsync());

    /// <summary>How many times <see cref="Reminder"/> did its work, by itself or in a flow. The to-do cannot tell: while one is open, the next is the same one.</summary>
    protected async Task<int> RemindersAsync(Workspace workspace)
    {
        var done = (await ExecutionsAsync(workspace)).Sum(execution =>
            RoutineExecutionResult.Parse(execution.ResultJson).Actions.Count(action => action is { Type: RoutineActionType.CreateActivity, Outcome: RoutineActionOutcomes.Done }));
        Assert.Equal(done > 0, await ReadAsync(workspace, db => db.InternalActivities.AnyAsync(activity => activity.EntityId == workspace.Booking.Id)));
        return done;
    }

    protected Task<Routine> RoutineAsync(Workspace workspace, Guid id) => ReadAsync(workspace, db => db.Routines.AsNoTracking().SingleAsync(routine => routine.Id == id));

    protected Task<T> ReadAsync<T>(Workspace workspace, Func<AppDbContext, Task<T>> read) => InOrgAsync(workspace.OrgId, services => read(services.GetRequiredService<AppDbContext>()));

    protected async Task<T> InOrgAsync<T>(Guid orgId, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        return await work(scope.ServiceProvider);
    }

    protected static async Task<JsonElement> BodyAsync(HttpResponseMessage response, System.Net.HttpStatusCode expected = System.Net.HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{(int)response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    protected static object RoutineBody(string name, bool active = true) => new
    {
        name,
        eventType = nameof(RoutineEventType.BookingModified),
        actions = JsonSerializer.Deserialize<JsonElement>(Reminder),
        active,
        testMode = false,
    };
}
