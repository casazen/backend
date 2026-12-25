using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public abstract class AgentEngineTestBase(AgentEngineFactory factory) : IClassFixture<AgentEngineFactory>
{
    protected const string OneAgent = """
        {
          "schema": 2,
          "goal": { "text": "La casa è pronta", "checks": ["steps.completed"] },
          "triggers": [{ "kind": "event", "event": "checkoutOccurred" }],
          "steps": [{ "key": "lavoro", "kind": "agent", "agentName": "Pulizie", "tools": ["test.look", "test.order", "test.flaky"] }],
          "loop": { "kind": "delegated", "maxAiDecisions": 10, "maxRevisions": 1, "onTransientError": "retryOnce", "onFailure": "handOver" },
          "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" },
          "ask": ["amount.over_limit"]
        }
        """;

    protected const string OneConfirm = """
        {
          "schema": 2,
          "goal": { "text": "Decide una persona" },
          "steps": [{ "key": "domanda", "kind": "confirm", "message": "Procedo?" }],
          "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" }
        }
        """;

    protected AgentEngineFactory Factory { get; } = factory;

    protected DateTime Now => Factory.Clock.GetUtcNow().UtcDateTime;

    protected sealed record Workspace(Guid OrgId, string OwnerId, Property Property, Booking Booking);

    protected async Task<Workspace> SeedAsync()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(Factory);
        var property = await Factory.SeedPropertyAsync(ownerId);
        var booking = await Factory.SeedBookingAsync(property, Now.AddDays(5));
        return new Workspace(orgId, ownerId, property, booking);
    }

    protected Task<Guid> ActiveFlowAsync(Workspace workspace, string definition, AgentAutonomy autonomy = AgentAutonomy.WithinLimits, string? name = null) =>
        InOrgAsync(workspace.OrgId, async services =>
        {
            var flows = services.GetRequiredService<IAgentFlowService>();
            var draft = new AgentFlowDraft(name ?? $"Flusso {Guid.NewGuid():N}", AgentFlowDefinition.Parse(JsonDocument.Parse(definition).RootElement), autonomy);
            var flow = await flows.CreateAsync(workspace.OrgId, workspace.OwnerId, draft, CancellationToken.None);
            await flows.ActivateAsync(workspace.OrgId, workspace.OwnerId, flow.Flow.Id, CancellationToken.None);
            return flow.Flow.Id;
        });

    protected async Task<Guid> StartAsync(Workspace workspace, Guid flowId)
    {
        var start = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentRunStarter>().StartAsync(
            new AgentRunRequest(workspace.OrgId, flowId, new AgentSubject(AgentSubjectTypes.Booking, workspace.Booking.Id), AgentTriggerKind.Request, $"request:{Guid.NewGuid():N}"),
            CancellationToken.None));
        Assert.Equal(AgentRunStartOutcome.Started, start.Outcome);
        return start.Run!.Id;
    }

    // Every tick has its own services, as after a restart: whatever is not in the database is gone.
    protected async Task<AgentRun> RunAsync(Workspace workspace, Guid runId, int maxTicks = 40)
    {
        for (var tick = 0; tick < maxTicks; tick++)
        {
            var result = await TickAsync(workspace, runId);
            if (result != AgentTickResult.Stepped)
                break;
        }

        return await FindRunAsync(runId);
    }

    protected Task ResumeAsync(Workspace workspace, Guid runId) =>
        InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentRunService>().ResumeAsync(workspace.OrgId, workspace.OwnerId, runId, CancellationToken.None));

    protected Task<AgentTickResult> TickAsync(Workspace workspace, Guid runId) =>
        InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentRunEngine>().TickAsync(runId, CancellationToken.None));

    protected async Task SweepAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentSweepJob>().ExecuteAsync(CancellationToken.None);
    }

    protected Task<Guid> RecordAsync(Workspace workspace, DomainEventType type, Guid? agentRunId = null) =>
        InOrgAsync(workspace.OrgId, async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            services.GetRequiredService<IDomainEventRecorder>().Record(
                type, workspace.Booking.Id, new { bookingId = workspace.Booking.Id, propertyId = workspace.Property.Id }, orgId: workspace.OrgId);
            var row = db.ChangeTracker.Entries<OutboxEvent>().Single().Entity;
            row.AgentRunId = agentRunId;
            await db.SaveChangesAsync();
            return row.Id;
        });

    protected async Task DispatchAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await ActivatorUtilities.CreateInstance<OutboxDispatcherJob>(scope.ServiceProvider).ExecuteAsync(CancellationToken.None);
    }

    protected Task<AgentAnswerResult> AnswerAsync(Workspace workspace, Guid runId, string option, object? value = null, string? userId = null) =>
        InOrgAsync(workspace.OrgId, async services =>
        {
            var wait = await services.GetRequiredService<AppDbContext>().AgentWaits.AsNoTracking().SingleAsync(w => w.RunId == runId && w.ResolvedAt == null);
            return await services.GetRequiredService<IAgentQuestions>().AnswerAsync(
                workspace.OrgId, wait.Id, userId ?? workspace.OwnerId, option, value is null ? null : AgentJson.ToElement(value), CancellationToken.None);
        });

    protected async Task<AgentRun> FindRunAsync(Guid runId)
    {
        AgentRun? run = null;
        await Factory.WithDbAsync(async db => run = await db.AgentRuns.IgnoreQueryFilters().AsNoTracking().SingleAsync(r => r.Id == runId));
        return run!;
    }

    protected async Task<List<AgentStep>> StepsAsync(Guid runId)
    {
        List<AgentStep> steps = [];
        await Factory.WithDbAsync(async db => steps = await db.AgentSteps.IgnoreQueryFilters().AsNoTracking().Where(s => s.RunId == runId).OrderBy(s => s.Number).ToListAsync());
        return steps;
    }

    protected async Task<List<AgentRun>> RunsOfAsync(Guid orgId)
    {
        List<AgentRun> runs = [];
        await Factory.WithDbAsync(async db => runs = await db.AgentRuns.IgnoreQueryFilters().AsNoTracking().Where(r => r.OrgId == orgId).OrderBy(r => r.StartedAt).ToListAsync());
        return runs;
    }

    protected async Task<T> InOrgAsync<T>(Guid orgId, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        return await work(scope.ServiceProvider);
    }

    protected static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    protected static async Task<JsonElement> ReadAsync(HttpResponseMessage response, System.Net.HttpStatusCode expected = System.Net.HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{(int)response.StatusCode}: {text}");
        return text.Length == 0 ? default : Json(text);
    }
}
