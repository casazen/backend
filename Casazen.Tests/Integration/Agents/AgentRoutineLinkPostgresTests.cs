using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services.Suggestions;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

/// <summary>A routine and its flow are the same thing seen from two pages.</summary>
public class AgentRoutineLinkPostgresTests(AgentRoutineFactory factory) : AgentRoutineTestBase(factory)
{
    [PostgresFact]
    public async Task List_RoutinesFromBefore_HaveOneFlowEachHoweverManyPeopleLook()
    {
        var workspace = await SeedAsync();
        var on = await SeedRoutineAsync(workspace, "Benvenuto");
        var trial = await SeedRoutineAsync(workspace, "benvenuto", testMode: true);
        var off = await SeedRoutineAsync(workspace, "Promemoria chiavi", active: false);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => FlowsAsync(workspace)));
        var flows = (await FlowsAsync(workspace)).Where(view => view.Flow.RoutineId is not null).ToList();

        Assert.Equal(3, await ReadAsync(workspace, db => db.AgentFlows.CountAsync()));
        Assert.Equal(3, await ReadAsync(workspace, db => db.AgentFlowVersions.CountAsync()));
        Assert.Equal(
            [(on, AgentFlowStatus.Active), (trial, AgentFlowStatus.Testing), (off, AgentFlowStatus.Paused)],
            flows.OrderBy(view => view.Flow.Status == AgentFlowStatus.Active ? 0 : view.Flow.Status == AgentFlowStatus.Testing ? 1 : 2).Select(view => (view.Flow.RoutineId!.Value, view.Flow.Status)));
        Assert.Equal(3, flows.Select(view => view.Flow.NormalizedName).Distinct().Count());
        Assert.All(flows, view =>
        {
            Assert.True(view.Definition.IsOnlyRoutine());
            Assert.Equal("bookingModified", Assert.Single(view.Definition.Triggers).Event);
            Assert.Equal((string.Empty, true), (view.Flow.CreatedByUserId, view.CanEdit));
        });
    }

    [PostgresFact]
    public async Task RoutinePages_EveryChange_IsTheChangeOfTheFlow()
    {
        var workspace = await SeedAsync();
        using var host = Factory.CreateAuthenticatedClient(workspace.OwnerId);

        var id = (await BodyAsync(await host.PostAsJsonAsync("/api/routines", RoutineBody("Chiavi")), HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var flow = await FlowOfAsync(workspace, id);
        Assert.Equal(("Chiavi", AgentFlowStatus.Active, workspace.OwnerId), (flow.Flow.Name, flow.Flow.Status, flow.Flow.CreatedByUserId));

        await BodyAsync(await host.PutAsJsonAsync($"/api/routines/{id}", new { name = "Chiavi di casa" }));
        await BodyAsync(await host.PutAsJsonAsync($"/api/routines/{id}/test-mode", new { testMode = true }));
        flow = await FlowOfAsync(workspace, id);
        Assert.Equal(("Chiavi di casa", AgentFlowStatus.Testing, AgentAutonomy.TestOnly), (flow.Flow.Name, flow.Flow.Status, flow.Flow.Autonomy));

        await BodyAsync(await host.PutAsJsonAsync($"/api/routines/{id}/active", new { active = false }));
        Assert.Equal(AgentFlowStatus.Paused, (await FlowOfAsync(workspace, id)).Flow.Status);

        Assert.Equal(HttpStatusCode.NoContent, (await host.DeleteAsync($"/api/routines/{id}")).StatusCode);
        Assert.DoesNotContain(await FlowsAsync(workspace), view => view.Flow.Id == flow.Flow.Id);
    }

    [PostgresFact]
    public async Task FlowPages_EveryChange_IsTheChangeOfTheRoutine()
    {
        var workspace = await SeedAsync();
        var id = await SeedRoutineAsync(workspace);
        var flowId = (await FlowOfAsync(workspace, id)).Flow.Id;
        using var host = Factory.CreateAuthenticatedClient(workspace.OwnerId);

        var renamed = await BodyAsync(await host.PatchAsJsonAsync($"/api/agents/flows/{flowId}", new { name = "Promemoria nuovo" }));
        Assert.Equal((id, "Promemoria nuovo"), (renamed.GetProperty("routine").GetProperty("id").GetGuid(), renamed.GetProperty("routine").GetProperty("name").GetString()));
        await BodyAsync(await host.PatchAsJsonAsync($"/api/agents/flows/{flowId}", new { autonomy = "testOnly" }));
        Assert.True((await RoutineAsync(workspace, id)).TestMode);
        var active = await BodyAsync(await host.PostAsync($"/api/agents/flows/{flowId}/activate", null));
        Assert.Equal(("active", false), (active.GetProperty("status").GetString(), (await RoutineAsync(workspace, id)).TestMode));
        await BodyAsync(await host.PostAsync($"/api/agents/flows/{flowId}/pause", null));
        Assert.False((await RoutineAsync(workspace, id)).Active);

        Assert.Equal(HttpStatusCode.NoContent, (await host.DeleteAsync($"/api/agents/flows/{flowId}")).StatusCode);
        Assert.False(await ReadAsync(workspace, db => db.Routines.AnyAsync()));
    }

    [PostgresFact]
    public async Task ExtendedFlow_PausedAndActivated_TakesItsRoutineAlong()
    {
        var workspace = await SeedAsync();
        var id = await SeedRoutineAsync(workspace);
        var flow = await ExtendAsync(workspace, id);
        using var host = Factory.CreateAuthenticatedClient(workspace.OwnerId);

        await BodyAsync(await host.PostAsync($"/api/agents/flows/{flow.Flow.Id}/pause", null));
        Assert.False((await RoutineAsync(workspace, id)).Active);
        await RecordAsync(workspace);
        await DispatchAsync();
        Assert.Equal(0, await RemindersAsync(workspace));

        await BodyAsync(await host.PutAsJsonAsync($"/api/routines/{id}/active", new { active = true }));
        Assert.Equal(AgentFlowStatus.Active, (await FlowOfAsync(workspace, id)).Flow.Status);
        var refused = await host.DeleteAsync($"/api/routines/{id}");
        Assert.Equal("agent_routine_in_use", (await BodyAsync(refused, HttpStatusCode.Conflict)).GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task RoutineWithoutAnAuthor_BelongsToTheAdministrators_AndTheOthersToWhoMadeThem()
    {
        var workspace = await SeedAsync();
        var managerId = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        var colleagueId = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.PropertyManager, ["short-rent"]);
        var old = await SeedRoutineAsync(workspace, "Di prima");
        using var manager = Factory.CreateAuthenticatedClient(managerId);
        using var colleague = Factory.CreateAuthenticatedClient(colleagueId);
        using var owner = Factory.CreateAuthenticatedClient(workspace.OwnerId);

        var mine = (await BodyAsync(await manager.PostAsJsonAsync("/api/routines", RoutineBody("Mia")), HttpStatusCode.Created)).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PutAsJsonAsync($"/api/routines/{old}/active", new { active = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await colleague.PutAsJsonAsync($"/api/routines/{mine}/active", new { active = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await colleague.DeleteAsync($"/api/agents/flows/{(await FlowOfAsync(workspace, mine)).Flow.Id}")).StatusCode);
        await BodyAsync(await manager.PutAsJsonAsync($"/api/routines/{mine}/active", new { active = false }));
        await BodyAsync(await owner.PutAsJsonAsync($"/api/routines/{old}/active", new { active = false }));

        var seen = (await BodyAsync(await manager.GetAsync("/api/agents/flows"))).EnumerateArray().Single(flow => flow.GetProperty("routineId").ValueKind == JsonValueKind.String && flow.GetProperty("routineId").GetGuid() == old);
        Assert.Equal((false, "Amministratori"), (seen.GetProperty("canEdit").GetBoolean(), seen.GetProperty("owner").GetProperty("name").GetString()));

        var copy = await BodyAsync(await colleague.PostAsJsonAsync($"/api/agents/flows/{(await FlowOfAsync(workspace, mine)).Flow.Id}/duplicate", new { name = "Mia, copia" }));
        Assert.Equal((true, "paused", colleagueId), (copy.GetProperty("canEdit").GetBoolean(), copy.GetProperty("status").GetString(), copy.GetProperty("createdBy").GetProperty("id").GetString()));
        Assert.NotEqual(mine, copy.GetProperty("routineId").GetGuid());
    }

    [PostgresFact]
    public async Task RoutineInTheFlowOfAnotherWorkspace_IsUnknown()
    {
        var (here, there) = (await SeedAsync(), await SeedAsync());
        var foreign = await SeedRoutineAsync(there);
        var definition = Parse(ThenAsk);
        definition = definition with { Steps = [.. definition.Steps, new() { Key = "altra", Kind = AgentStepKind.Routine, Routine = foreign.ToString("D"), After = ["domanda"] }] };

        await Assert.ThrowsAnyAsync<DomainRuleException>(() =>
            InFlowsAsync(here, flows => flows.CreateAsync(here.OrgId, here.OwnerId, new AgentFlowDraft("Non mia", definition), CancellationToken.None)));

        Assert.Null((await RoutineAsync(there, foreign)).AgentFlowId);
    }

    [PostgresFact]
    public async Task WorkOfTheRoutine_IsAmongTheRunsAndInTheNumbers()
    {
        var workspace = await SeedAsync();
        var id = await SeedRoutineAsync(workspace);
        await RecordAsync(workspace);
        await DispatchAsync();
        using var host = Factory.CreateAuthenticatedClient(workspace.OwnerId);

        var run = Assert.Single((await BodyAsync(await host.GetAsync("/api/agents/runs"))).EnumerateArray());
        Assert.Equal(("done", workspace.Booking.Id, 0), (run.GetProperty("status").GetString(), run.GetProperty("subject").GetProperty("id").GetGuid(), run.GetProperty("tokens").GetInt32()));
        Assert.Single((await BodyAsync(await host.GetAsync($"/api/agents/runs?subjectId={workspace.Booking.Id}"))).EnumerateArray());
        Assert.Empty((await BodyAsync(await host.GetAsync("/api/agents/runs?status=failed"))).EnumerateArray());

        var runId = run.GetProperty("id").GetGuid();
        var detail = await BodyAsync(await host.GetAsync($"/api/agents/runs/{runId}"));
        Assert.Equal("Crea un promemoria manuale", Assert.Single(detail.GetProperty("steps").EnumerateArray()).GetProperty("title").GetString());
        var refused = await BodyAsync(await host.PostAsync($"/api/agents/runs/{runId}/cancel", null), HttpStatusCode.Conflict);
        Assert.Equal("agent_run_belongs_to_routine", refused.GetProperty("code").GetString());

        var stats = (await FlowOfAsync(workspace, id)).Stats;
        Assert.Equal((1, 1, 0, 0), (stats.Done30Days, stats.Total30Days, stats.AskedYou30Days, stats.Running));
        var counts = (await BodyAsync(await host.GetAsync("/api/agents/overview"))).GetProperty("counts");
        Assert.Equal((1, 1), (counts.GetProperty("flows").GetInt32() - (await BuiltinsAsync(workspace)), counts.GetProperty("runsToday").GetInt32()));
        Assert.False(await ReadAsync(workspace, db => db.AgentRuns.AnyAsync()));
    }

    [PostgresFact]
    public async Task WorkOfTheRoutine_InsideAFlow_IsCountedOnce()
    {
        var workspace = await SeedAsync();
        var id = await SeedRoutineAsync(workspace);
        await ExtendAsync(workspace, id);
        await RecordAsync(workspace);
        await DispatchAsync();
        var run = await RunAsync(workspace, Assert.Single(await RunsOfAsync(workspace)).Id);
        await InRunsAsync(workspace, async runs =>
        {
            var question = (await runs.GetAsync(workspace.OrgId, workspace.OwnerId, run.Id, CancellationToken.None)).OpenWait!;
            return await runs.AnswerAsync(workspace.OrgId, workspace.OwnerId, run.Id, question.Id, AgentAnswerOptions.Approve, null, null, CancellationToken.None);
        });
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, run.Id)).Status);

        var shown = await InRunsAsync(workspace, runs => runs.ListAsync(workspace.OrgId, workspace.OwnerId, new AgentRunFilter(), CancellationToken.None));
        Assert.Equal(run.Id, Assert.Single(shown).Run.Id);
        var stats = (await FlowOfAsync(workspace, id)).Stats;
        Assert.Equal((1, 1, 1, 0), (stats.Done30Days, stats.Total30Days, stats.AskedYou30Days, stats.Running));
    }

    [PostgresFact]
    public async Task WorkOfTheRoutine_ForWhoReachesSomeHousesOnly_IsNotShown()
    {
        var workspace = await SeedAsync();
        await SeedRoutineAsync(workspace);
        await RecordAsync(workspace);
        await DispatchAsync();
        await FlowsAsync(workspace);
        var partialId = await OrgTeamHttp.AddMemberAsync(Factory, workspace.OrgId, OrgRole.Collaborator, ["short-rent"]);
        await Factory.WithDbAsync(async db =>
        {
            (await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == partialId)).PropertyScope = PropertyScope.Selected;
            await db.SaveChangesAsync();
        });
        using var partial = Factory.CreateAuthenticatedClient(partialId);

        Assert.Empty((await BodyAsync(await partial.GetAsync("/api/agents/runs"))).EnumerateArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await partial.PostAsJsonAsync("/api/routines", RoutineBody("Non posso"))).StatusCode);
    }

    [PostgresFact]
    public async Task Trial_OfARoutine_SaysWhatItWouldDoAndDoesNothing()
    {
        var workspace = await SeedAsync();
        var flow = await FlowOfAsync(workspace, await SeedRoutineAsync(workspace));
        using var host = Factory.CreateAuthenticatedClient(workspace.OwnerId);

        var trial = await BodyAsync(await host.PostAsJsonAsync($"/api/agents/flows/{flow.Flow.Id}/test", new { subjectId = workspace.Booking.Id }));

        Assert.Equal("ok", Assert.Single(trial.GetProperty("cases").EnumerateArray()).GetProperty("outcome").GetString());
        Assert.Equal((0, 0), (await RemindersAsync(workspace), (await ExecutionsAsync(workspace)).Count));
    }

    [PostgresFact]
    public async Task TrialOfADraft_LooksForTheCasesTheRoutineStartsFrom()
    {
        var workspace = await SeedAsync();
        await Factory.SeedBookingAsync(workspace.Property, TimeProvider.System.TodayInRome().AddDays(-10));
        var stays = await FlowOfAsync(workspace, await SeedRoutineAsync(workspace));
        var jobs = await FlowOfAsync(workspace, await SeedRoutineAsync(workspace, "Lavoro finito", start: RoutineEventType.ActivityCompleted));

        Assert.Equal((AgentSubjectTypes.Booking, AgentTrialOutcome.Ok), Assert.Single(await TryNextAsync(stays)));
        Assert.Empty(await TryNextAsync(jobs));

        async Task<IEnumerable<(string, AgentTrialOutcome)>> TryNextAsync(AgentFlowView flow)
        {
            var draft = new AgentTrialDraft(flow.Flow.Name, flow.Definition with { Triggers = [] }, [], flow.Flow.Id);
            var trial = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentTrialService>().TryDraftAsync(workspace.OrgId, workspace.OwnerId, draft, CancellationToken.None));
            return trial.Cases.Select(tried => (tried.Subject.Type, tried.Outcome));
        }
    }

    [PostgresFact]
    public async Task Suggestions_KnowThatAFlowStartsWithItsRoutine()
    {
        var workspace = await SeedAsync();
        var flow = await FlowOfAsync(workspace, await SeedRoutineAsync(workspace, start: RoutineEventType.CheckoutOccurred));
        var request = OperatorActionCatalog.Find(OperatorActionCodes.CleaningRequest)!;
        Assert.False(await IsCoveredAsync());

        var cleaning = Parse("""
            {
              "schema": 2,
              "goal": { "text": "La casa pulita", "checks": ["steps.completed"] },
              "steps": [{ "key": "pulizie", "kind": "agent", "tools": ["supplier.request"] }],
              "loop": { "kind": "delegated", "maxAiDecisions": 4, "maxRevisions": 1, "onTransientError": "retryOnce", "onFailure": "stop" },
              "ask": ["amount.over_limit"]
            }
            """);
        var definition = flow.Definition with { Goal = cleaning.Goal, Steps = [.. flow.Definition.Steps, cleaning.Steps[0] with { After = [flow.Definition.Steps[0].Key] }], Loop = cleaning.Loop, Ask = cleaning.Ask };
        await InFlowsAsync(workspace, flows => flows.AddVersionAsync(
            workspace.OrgId, workspace.OwnerId, flow.Flow.Id, new AgentVersionDraft(definition, "Aggiungo le pulizie", flow.Version.Number), CancellationToken.None));

        Assert.True(await IsCoveredAsync());

        Task<bool> IsCoveredAsync() => InOrgAsync(workspace.OrgId, async services =>
            (await services.GetRequiredService<AutomationCoverage>().LoadAsync(workspace.OrgId, workspace.OwnerId, CancellationToken.None)).Covers(request, workspace.Property.Id, null));
    }

    private async Task<int> BuiltinsAsync(Workspace workspace) => (await FlowsAsync(workspace)).Count(view => view.Flow.BuiltinKey is not null);
}
