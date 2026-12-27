using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

/// <summary>One event, one time the work: whoever starts it, the routine by itself or the flow around it.</summary>
public class AgentRoutineOncePostgresTests(AgentRoutineFactory factory) : AgentRoutineTestBase(factory)
{
    [PostgresFact]
    public async Task SameRoutine_AloneThenInAFlowThenAlone_WorksOnceForEachEvent()
    {
        var workspace = await SeedAsync();
        var routineId = await SeedRoutineAsync(workspace);

        var alone = await RecordAsync(workspace);
        await DispatchAsync();
        await DeliverAgainAsync(alone);
        Assert.Equal(1, await RemindersAsync(workspace));
        Assert.Empty(await RunsOfAsync(workspace));

        var flow = await ExtendAsync(workspace, routineId);
        Assert.Equal((AgentFlowStatus.Active, (Guid?)flow.Flow.Id), (flow.Flow.Status, (await RoutineAsync(workspace, routineId)).AgentFlowId));
        await DeliverAgainAsync(alone);
        Assert.Empty(await RunsOfAsync(workspace));

        var inside = await RecordAsync(workspace);
        await DispatchAsync();
        var run = Assert.Single(await RunsOfAsync(workspace));
        Assert.Equal((flow.Flow.Id, AgentTriggerKind.Event, 1), (run.FlowId, run.TriggerKind, await RemindersAsync(workspace)));
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, run.Id)).Status);
        await DeliverAgainAsync(inside);
        await RunAsync(workspace, run.Id);
        Assert.Equal(2, await RemindersAsync(workspace));
        Assert.Equal([null, run.Id], (await ExecutionsAsync(workspace)).Select(e => e.AgentRunId));

        await InRunsAsync(workspace, runs => runs.CancelAsync(workspace.OrgId, workspace.OwnerId, run.Id, CancellationToken.None));
        var back = await InFlowsAsync(workspace, flows => flows.RestoreAsync(workspace.OrgId, workspace.OwnerId, flow.Flow.Id, 1, CancellationToken.None));
        Assert.True(back.Definition.IsOnlyRoutine());
        var routine = await RoutineAsync(workspace, routineId);
        Assert.Equal((true, null), (routine.Active, routine.AgentFlowId));

        await RecordAsync(workspace);
        await DispatchAsync();
        await DeliverAgainAsync(inside);
        Assert.Equal(3, await RemindersAsync(workspace));
        Assert.Single(await RunsOfAsync(workspace));
    }

    [PostgresFact]
    public async Task EngineSwitchedOff_TheRoutineWorksByItselfAndTheFlowDoesNot()
    {
        var workspace = await SeedAsync();
        var routineId = await SeedRoutineAsync(workspace);
        var flow = await ExtendAsync(workspace, routineId);
        Factory.SwitchEngine(on: false);
        try
        {
            var eventId = await RecordAsync(workspace);
            await DispatchAsync();
            Assert.Equal(1, await RemindersAsync(workspace));
            Assert.Empty(await RunsOfAsync(workspace));

            Factory.SwitchEngine(on: true);
            await DeliverAgainAsync(eventId);
            Assert.Empty(await RunsOfAsync(workspace));
        }
        finally
        {
            Factory.SwitchEngine(on: true);
        }

        Assert.Equal(flow.Flow.Id, (await RoutineAsync(workspace, routineId)).AgentFlowId);
        await RecordAsync(workspace);
        await DispatchAsync();
        await RunAsync(workspace, Assert.Single(await RunsOfAsync(workspace)).Id);
        Assert.Equal(2, await RemindersAsync(workspace));
    }

    [PostgresFact]
    public async Task EngineSwitchedOffDuringARun_TheRunWaitsAndDoesNotRepeatTheWork()
    {
        var workspace = await SeedAsync();
        await ExtendAsync(workspace, await SeedRoutineAsync(workspace));
        var eventId = await RecordAsync(workspace);
        await DispatchAsync();
        var run = Assert.Single(await RunsOfAsync(workspace));

        Factory.SwitchEngine(on: false);
        try
        {
            await RunAsync(workspace, run.Id);
            Assert.Equal(0, await RemindersAsync(workspace));
            await DeliverAgainAsync(eventId);
            Assert.Equal(1, await RemindersAsync(workspace));
        }
        finally
        {
            Factory.SwitchEngine(on: true);
        }

        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, run.Id)).Status);
        Assert.Equal(1, await RemindersAsync(workspace));
    }

    [PostgresFact]
    public async Task FlowAlreadyBusyOnTheCase_TheRoutineStillAnswersTheNextEvent()
    {
        var workspace = await SeedAsync();
        await ExtendAsync(workspace, await SeedRoutineAsync(workspace));
        await RecordAsync(workspace);
        await DispatchAsync();
        await RunAsync(workspace, Assert.Single(await RunsOfAsync(workspace)).Id);

        await RecordAsync(workspace);
        await DispatchAsync();

        Assert.Equal(2, await RemindersAsync(workspace));
        Assert.Single(await RunsOfAsync(workspace));
    }

    [PostgresFact]
    public async Task HandOverWhileEventsArrive_EveryEventIsWorkedOnce()
    {
        var workspace = await SeedAsync();
        var routineId = await SeedRoutineAsync(workspace);
        await FlowOfAsync(workspace, routineId);
        List<Guid> events = [];
        for (var i = 0; i < 4; i++)
            events.Add(await RecordAsync(workspace));

        await Task.WhenAll(DispatchAsync(), ExtendAsync(workspace, routineId), DispatchAsync());
        await DispatchAsync();
        foreach (var run in await RunsOfAsync(workspace))
            await RunAsync(workspace, run.Id);

        Assert.Equal(events.Order(), (await ExecutionsAsync(workspace)).Select(e => Guid.Parse(e.EventId)).Order());
        Assert.Equal(events.Count, await RemindersAsync(workspace));
    }

    [PostgresFact]
    public async Task RoutineInAnotherFlow_NoLongerStartsByItself()
    {
        var workspace = await SeedAsync();
        var routineId = await SeedRoutineAsync(workspace);
        var own = await FlowOfAsync(workspace, routineId);
        var other = await InFlowsAsync(workspace, flows => flows.CreateAsync(workspace.OrgId, workspace.OwnerId, new AgentFlowDraft("Dopo la conferma", AskThenRoutine(routineId)), CancellationToken.None));
        Assert.Null((await RoutineAsync(workspace, routineId)).AgentFlowId);

        await InFlowsAsync(workspace, flows => flows.ActivateAsync(workspace.OrgId, workspace.OwnerId, other.Flow.Id, CancellationToken.None));
        await RecordAsync(workspace);
        await DispatchAsync();

        Assert.Equal(0, await RemindersAsync(workspace));
        Assert.Empty(await RunsOfAsync(workspace));
        Assert.DoesNotContain(await FlowsAsync(workspace), view => view.Flow.Id == own.Flow.Id);

        await InFlowsAsync(workspace, async flows =>
        {
            await flows.DeleteAsync(workspace.OrgId, workspace.OwnerId, other.Flow.Id, CancellationToken.None);
            return true;
        });
        var routine = await RoutineAsync(workspace, routineId);
        Assert.Equal((false, null), (routine.Active, routine.AgentFlowId));
        Assert.Equal((own.Flow.Id, AgentFlowStatus.Paused), ((await FlowOfAsync(workspace, routineId)).Flow.Id, (await FlowOfAsync(workspace, routineId)).Flow.Status));
    }

    [PostgresFact]
    public async Task RoutineThatWaits_KeepsTheRunWaitingUntilItEnds()
    {
        var workspace = await SeedAsync();
        await ExtendAsync(workspace, await SeedRoutineAsync(
            workspace, actions: """[{"type":"Wait","config":{"hours":2}},{"type":"CreateActivity","config":{"text":"Dopo due ore (TEST)","dueInDays":1}}]"""));
        await RecordAsync(workspace);
        await DispatchAsync();
        var run = await RunAsync(workspace, Assert.Single(await RunsOfAsync(workspace)).Id);
        var execution = Assert.Single(await ExecutionsAsync(workspace));
        Assert.Equal((AgentRunStatus.Waiting, RoutineExecutionOutcomes.Waiting, 0), (run.Status, execution.Outcome, await RemindersAsync(workspace)));

        await Factory.WithDbAsync(db => db.RoutineExecutions.IgnoreQueryFilters().Where(e => e.Id == execution.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(e => e.ResumeAt, DateTime.UtcNow.AddMinutes(-1))));
        await InOrgAsync(workspace.OrgId, async services =>
        {
            await services.GetRequiredService<IRoutineService>().ResumeAsync(execution.Id);
            return true;
        });
        Assert.Equal(1, await RemindersAsync(workspace));
        Assert.Equal(run.Id, await ReadAsync(workspace, db => db.InternalActivities.AsNoTracking().Where(activity => activity.EntityId == workspace.Booking.Id).Select(activity => activity.AgentRunId).SingleAsync()));

        await Factory.WithDbAsync(db => db.AgentWaits.IgnoreQueryFilters().Where(w => w.RunId == run.Id).ExecuteUpdateAsync(set => set.SetProperty(w => w.WakeAt, DateTime.UtcNow.AddMinutes(-1))));
        await InOrgAsync(workspace.OrgId, async services =>
        {
            var wait = await services.GetRequiredService<Casazen.Infrastructure.Data.AppDbContext>().AgentWaits.AsNoTracking().SingleAsync(w => w.RunId == run.Id && w.ResolvedAt == null);
            await services.GetRequiredService<IAgentQuestions>().WakeAsync(workspace.OrgId, wait.Id, AgentAnswerOptions.Time, null, CancellationToken.None);
            return true;
        });
        await RunAsync(workspace, run.Id);
        var question = await ReadAsync(workspace, db => db.AgentWaits.AsNoTracking().SingleAsync(w => w.RunId == run.Id && w.ResolvedAt == null));
        Assert.Equal((AgentWaitKind.Confirmation, 1), (question.Kind, await RemindersAsync(workspace)));
    }

    [PostgresFact]
    public async Task WaitsOfTheRoutine_AreTimeOfTheRun_AlsoWhenTheStayMoves()
    {
        var workspace = await SeedAsync();
        var routineId = await SeedRoutineAsync(workspace, actions: """[{"type":"Wait","config":{"days":3}},{"type":"CreateActivity","config":{"text":"Dopo tre giorni (TEST)","dueInDays":1}}]""");
        var flow = await ExtendAsync(workspace, routineId);
        var untilTheStayEnds = flow.Definition with { Goal = flow.Definition.Goal! with { Deadline = new AgentFlowDeadline(AgentDeadlineAnchors.CheckOut, 0) } };
        await InFlowsAsync(workspace, flows => flows.AddVersionAsync(
            workspace.OrgId, workspace.OwnerId, flow.Flow.Id, new AgentVersionDraft(untilTheStayEnds, "Entro la partenza", flow.Version.Number), CancellationToken.None));
        await RecordAsync(workspace);
        await DispatchAsync();
        var run = await RunAsync(workspace, Assert.Single(await RunsOfAsync(workspace)).Id);

        // The stay ends on the eighth day: after the seven days of a run, before the three more of the wait.
        Assert.InRange(run.Deadline, run.StartedAt.AddDays(7), run.StartedAt.AddDays(9));

        await Factory.WithDbAsync(db => db.Bookings.IgnoreQueryFilters().Where(b => b.Id == workspace.Booking.Id).ExecuteUpdateAsync(set => set.SetProperty(b => b.CheckOutDate, b => b.CheckOutDate.AddDays(20))));
        run = await RunAsync(workspace, run.Id);

        Assert.Equal((AgentRunStatus.Waiting, run.StartedAt.AddDays(10)), (run.Status, run.Deadline));
    }

    private static AgentFlowDefinition AskThenRoutine(Guid routineId) => Parse($$"""
        {
          "schema": 2,
          "goal": { "text": "Prima chiedo, poi parte la routine" },
          "limits": { "maxSteps": 12 },
          "steps": [
            { "key": "domanda", "kind": "confirm", "message": "Procedo?" },
            { "key": "promemoria", "kind": "routine", "routine": "{{routineId}}", "after": ["domanda"] }
          ]
        }
        """);
}
