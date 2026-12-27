using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public class AgentRunEnginePostgresTests(AgentEngineFactory factory) : AgentEngineTestBase(factory)
{
    [PostgresFact]
    public async Task Run_WithinLimits_ActsAloneAndReachesItsGoal()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        Factory.Model.WillCall(workspace.OrgId, "test.look", new { day = "domani" });
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Rossi", amount = 45 });
        Factory.Model.WillFinish(workspace.OrgId, output: new { order = "A1" });

        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.Done, AgentReasons.GoalReached), (run.Status, run.StatusCode));
        Assert.Equal(1, Factory.Probe.OrdersOf(workspace.OrgId));
        Assert.Equal((3, 300), (run.AiDecisions, run.TokensUsed));
        var steps = await StepsAsync(runId);
        Assert.Equal(["test.look", "test.order", null], steps.Select(step => step.Tool));
        Assert.All(steps, step => Assert.Equal(AgentStepOutcome.Ok, step.Outcome));
    }

    [PostgresFact]
    public async Task Run_OverTheLimit_WaitsForThePersonAndGoesOnWithoutAskingTheModelAgain()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Bianchi", amount = 90 });

        var waiting = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.WaitingPerson, AgentReasons.ToolAmountOverLimit), (waiting.Status, waiting.StatusCode));
        Assert.Equal(0, Factory.Probe.OrdersOf(workspace.OrgId));
        await Factory.WithDbAsync(async db =>
        {
            var item = await db.ApprovalQueueItems.IgnoreQueryFilters().SingleAsync(i => i.OrgId == workspace.OrgId);
            Assert.Equal((ApprovalItemTypes.AgentAction, ApprovalStatus.Pending), (item.ItemType, item.Status));
        });

        Assert.Equal(AgentAnswerResult.Answered, await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve));
        Factory.Model.WillFinish(workspace.OrgId);
        var done = await RunAsync(workspace, runId);

        Assert.Equal(AgentRunStatus.Done, done.Status);
        Assert.Equal(1, Factory.Probe.OrdersOf(workspace.OrgId));
        Assert.Equal(2, done.AiDecisions);
    }

    [PostgresFact]
    public async Task Run_PersonSaysNo_ActionIsNotDone()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Bianchi", amount = 90 });
        await RunAsync(workspace, runId);

        Assert.Equal(AgentAnswerResult.Answered, await AnswerAsync(workspace, runId, AgentAnswerOptions.Reject));
        Factory.Model.WillFinish(workspace.OrgId, "needsPerson", summary: "Chi chiamo?");
        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.WaitingPerson, AgentReasons.AiAsksPerson), (run.Status, run.StatusCode));
        Assert.Equal(0, Factory.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Run_PersonWritesAHigherAmount_CoversTheNextOfferUpToThat()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Bianchi", amount = 90 });
        await RunAsync(workspace, runId);

        Assert.Equal(AgentAnswerResult.Answered, await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve, 100));
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Verdi", amount = 95 });
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Neri", amount = 120 });
        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.WaitingPerson, AgentReasons.ToolAmountOverLimit), (run.Status, run.StatusCode));
        Assert.Equal(2, Factory.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Run_StoppedBetweenChoiceAndAction_DoesTheChosenActionOnce()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Rossi", amount = 45 });
        Assert.Equal(AgentTickResult.Stepped, await TickAsync(workspace, runId));
        Assert.Equal(0, Factory.Probe.OrdersOf(workspace.OrgId));

        await SweepAsync();
        Assert.Equal(AgentTickResult.Stepped, await TickAsync(workspace, runId));
        Assert.Equal(1, Factory.Probe.OrdersOf(workspace.OrgId));

        // The process died after the order and before the engine wrote it: the row of the run goes back to what it was.
        await Factory.WithDbAsync(async db =>
        {
            var state = await db.AgentRuns.IgnoreQueryFilters().SingleAsync(r => r.Id == runId);
            var step = await db.AgentSteps.IgnoreQueryFilters().SingleAsync(s => s.RunId == runId);
            var saved = AgentStateOf(state.StateJson);
            var progress = saved.Of("lavoro");
            var turn = Assert.Single(progress.Memory.Turns);
            progress.Memory.Turns.Clear();
            progress.Memory.Pending = new(turn.CallId, turn.Tool, turn.Arguments);
            progress.Action = 0;
            state.StateJson = Casazen.Core.Agents.Models.AgentJson.Serialize(saved);
            step.Outcome = null;
            step.CompletedAt = null;
            await db.SaveChangesAsync();
        });
        Factory.Model.WillFinish(workspace.OrgId);
        var run = await RunAsync(workspace, runId);

        Assert.Equal(AgentRunStatus.Done, run.Status);
        Assert.Equal(1, Factory.Probe.OrdersOf(workspace.OrgId));
        var again = (await StepsAsync(runId)).Single(s => s.Tool == "test.order");
        Assert.Equal((2, AgentStepOutcome.Ok), (again.Attempts, again.Outcome));
    }

    [PostgresFact]
    public async Task Run_ServiceDoesNotAnswer_RetriesOnceThenGoesToAPerson()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        Factory.Probe.Failures[workspace.OrgId] = 5;
        Factory.Model.WillCall(workspace.OrgId, "test.flaky", new { });

        var paused = await RunAsync(workspace, runId);
        Assert.Equal(AgentRunStatus.Running, paused.Status);
        Assert.True(paused.NextStepAt > Now);
        Assert.Equal(AgentTickResult.NothingToDo, await TickAsync(workspace, runId));

        Factory.Clock.Advance(TimeSpan.FromMinutes(2));
        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.ToolUnavailable), (run.Status, run.StatusCode));
        var calls = Factory.Probe.FlakyCalls.Where(call => call.OrgId == workspace.OrgId).ToList();
        Assert.Equal(2, calls.Count);
        Assert.Single(calls.Select(call => call.IdempotencyKey).Distinct());
        Assert.Single(await StepsAsync(runId));
    }

    [PostgresFact]
    public async Task Run_ResumedAfterAnActionThatBroke_DoesThatActionOnce()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        Factory.Probe.BrokenOrders[workspace.OrgId] = 2;
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Rossi", amount = 45 });

        var broken = await RunAsync(workspace, runId);
        await ResumeAsync(workspace, runId);
        var stillBroken = await RunAsync(workspace, runId);
        await ResumeAsync(workspace, runId);
        Factory.Model.WillFinish(workspace.OrgId);
        var done = await RunAsync(workspace, runId);

        Assert.All([broken, stillBroken], run => Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.ToolError), (run.Status, run.StatusCode)));
        Assert.Equal((AgentRunStatus.Done, 2), (done.Status, done.AiDecisions));
        Assert.Equal(1, Factory.Probe.OrdersOf(workspace.OrgId));
        await Factory.WithDbAsync(async db =>
            Assert.Equal(AgentStepOutcome.Ok, (await db.AgentToolExecutions.IgnoreQueryFilters().SingleAsync(row => row.OrgId == workspace.OrgId)).Outcome));
    }

    [PostgresFact]
    public async Task Run_SameActionTwice_GoesToAPersonWithoutDoingIt()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Rossi", amount = 45 });
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { amount = 45, who = "Rossi" });

        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.SameAction), (run.Status, run.StatusCode));
        Assert.Equal(1, Factory.Probe.OrdersOf(workspace.OrgId));
        await Factory.WithDbAsync(async db =>
            Assert.True(await db.InAppNotifications.IgnoreQueryFilters().AnyAsync(n => n.UserId == workspace.OwnerId && n.Type == AgentNotificationTypes.HandedOver)));
    }

    [PostgresFact]
    public async Task Run_HandedToAPersonWhoWantsNoCounter_DoesNotRingTheBell()
    {
        var workspace = await SeedAsync();
        await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<INotificationPreferenceService>().SaveAsync(
            workspace.OwnerId, new NotificationPreferencesUpdate(null, [new NotificationEventUpdate(NotificationEventType.AiDraftToApprove, NotificationChannels.Email)]), CancellationToken.None));
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        Factory.Model.WillAnswer(workspace.OrgId, AgentModelReplyKind.OutOfCredit);

        Assert.Equal(AgentRunStatus.HandedOver, (await RunAsync(workspace, runId)).Status);
        await Factory.WithDbAsync(async db => Assert.False(await db.InAppNotifications.IgnoreQueryFilters().AnyAsync(n => n.UserId == workspace.OwnerId && n.EntityId == runId)));
    }

    [PostgresTheory]
    [InlineData("\"maxSteps\": 2, \"maxTokens\": 60000", AgentReasons.StepLimit)]
    [InlineData("\"maxSteps\": 12, \"maxTokens\": 1000", AgentReasons.TokenLimit)]
    public async Task Run_OverItsLimits_GoesToAPerson(string limits, string reason)
    {
        var workspace = await SeedAsync();
        var definition = OneAgent.Replace("\"maxSteps\": 12, \"maxTokens\": 60000", limits, StringComparison.Ordinal);
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, definition));
        for (var day = 1; day <= 4; day++)
            Factory.Model.WillCall(workspace.OrgId, "test.look", new { day = $"giorno {day}" }, tokens: 400);

        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.HandedOver, reason), (run.Status, run.StatusCode));
    }

    // Each run is within its own limit: it is the flow that starts too often, and it stops before the credit of the organization is over.
    [PostgresFact]
    public async Task Run_WhenTheFlowUsedTheTokensOfTheDay_GoesToAPerson_AndTheOtherFlowsGoOn()
    {
        var workspace = await SeedAsync();
        var (busy, other) = (await ActiveFlowAsync(workspace, OneAgent), await ActiveFlowAsync(workspace, OneAgent));
        Factory.Model.WillFinish(workspace.OrgId);
        var before = await RunAsync(workspace, await StartAsync(workspace, busy));
        await Factory.WithDbAsync(db => db.AgentRuns.IgnoreQueryFilters().Where(run => run.Id == before.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(run => run.TokensUsed, new AgentEngineOptions().MaxFlowTokensPerDay)));

        var stopped = await RunAsync(workspace, await StartAsync(workspace, busy));
        Factory.Model.WillFinish(workspace.OrgId);
        var going = await RunAsync(workspace, await StartAsync(workspace, other));

        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.FlowDayLimit, 0), (stopped.Status, stopped.StatusCode, stopped.AiDecisions));
        Assert.Equal(AgentRunStatus.Done, going.Status);

        Factory.Clock.Advance(TimeSpan.FromDays(1));
        Factory.Model.WillFinish(workspace.OrgId);
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, await StartAsync(workspace, busy))).Status);
    }

    [PostgresFact]
    public async Task Run_DecisionsOver_GoesToAPerson()
    {
        var workspace = await SeedAsync();
        var definition = OneAgent.Replace("\"maxAiDecisions\": 10", "\"maxAiDecisions\": 2", StringComparison.Ordinal);
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, definition));
        for (var day = 1; day <= 3; day++)
            Factory.Model.WillCall(workspace.OrgId, "test.look", new { day = $"giorno {day}" });

        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.DecisionLimit), (run.Status, run.StatusCode));
        Assert.Equal(2, run.AiDecisions);
    }

    [PostgresFact]
    public async Task Run_DeadlinePassedWhileItWaits_GoesToAPersonAndTheQuestionLeavesTheQueue()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneConfirm));
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, runId)).Status);

        Factory.Clock.Advance(TimeSpan.FromHours(49));
        await SweepAsync();
        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.ConfirmExpired), (run.Status, run.StatusCode));
        await Factory.WithDbAsync(async db =>
            Assert.Equal(ApprovalStatus.Expired, (await db.ApprovalQueueItems.IgnoreQueryFilters().SingleAsync(i => i.OrgId == workspace.OrgId)).Status));
    }

    [PostgresFact]
    public async Task Run_CheckNotReady_WaitsAndGoesOnWithTheNextEventOfTheCase()
    {
        const string definition = """
            {
              "schema": 2,
              "goal": { "text": "Controllata" },
              "steps": [{ "key": "controllo", "kind": "check", "input": ["test.ready"] }, { "key": "domanda", "kind": "confirm", "after": ["controllo"], "message": "Avviso?" }],
              "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" }
            }
            """;
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, definition));
        Assert.Equal(AgentRunStatus.Waiting, (await RunAsync(workspace, runId)).Status);

        Factory.Probe.Ready[workspace.Booking.Id] = true;
        await RecordAsync(workspace, DomainEventType.BookingModified);
        await DispatchAsync();
        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.WaitingPerson, AgentReasons.ConfirmStep), (run.Status, run.StatusCode));
        var steps = await StepsAsync(runId);
        Assert.Equal(["controllo", "domanda"], steps.Select(step => step.StepKey));
        Assert.Equal(AgentStepOutcome.Ok, steps[0].Outcome);
    }

    [PostgresFact]
    public async Task Run_CheckSaysNo_SendsTheWorkBackAtMostAsAgreed()
    {
        const string definition = """
            {
              "schema": 2,
              "goal": { "text": "Fatta bene", "checks": ["steps.completed"] },
              "steps": [
                { "key": "lavoro", "kind": "agent", "tools": ["test.look"] },
                { "key": "controllo", "kind": "check", "after": ["lavoro"], "input": ["test.ready"], "onReject": { "to": "lavoro", "max": 1 } }
              ],
              "loop": { "kind": "delegated", "maxAiDecisions": 10, "maxRevisions": 1, "onTransientError": "retryOnce", "onFailure": "handOver" },
              "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" },
              "ask": ["amount.over_limit"]
            }
            """;
        var workspace = await SeedAsync();
        Factory.Probe.Ready[workspace.Booking.Id] = false;
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, definition));
        Factory.Model.WillFinish(workspace.OrgId);
        Factory.Model.WillFinish(workspace.OrgId);

        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.RevisionLimit), (run.Status, run.StatusCode));
        Assert.Equal(["lavoro", "controllo", "lavoro", "controllo"], (await StepsAsync(runId)).Select(step => step.StepKey));
        Assert.Contains(Factory.Model.Requests.Last(request => request.OrgId == workspace.OrgId).Messages, message => message.Content.Contains("refused", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task Run_StepWithoutItsExecutor_GoesToAPersonWithAClearReason()
    {
        const string definition = """
            { "schema": 2, "goal": { "text": "Avvisa" }, "steps": [{ "key": "avviso", "kind": "builtin", "target": "un-lavoro-di-prima" }] }
            """;
        var workspace = await SeedAsync();
        var flowId = await InOrgAsync(workspace.OrgId, async services =>
        {
            var db = services.GetRequiredService<Casazen.Infrastructure.Data.AppDbContext>();
            var flow = new AgentFlow
            {
                OrgId = workspace.OrgId,
                Name = "Avviso",
                NormalizedName = AgentFlow.NormalizeName("Avviso"),
                CreatedByUserId = workspace.OwnerId,
                OwnerUserId = workspace.OwnerId,
                ActiveVersion = 1,
                LastVersion = 1,
                Status = AgentFlowStatus.Active,
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            db.Add(flow);
            db.Add(new AgentFlowVersion
            {
                OrgId = workspace.OrgId,
                FlowId = flow.Id,
                Number = 1,
                Schema = 2,
                Goal = "Avvisa",
                DefinitionJson = definition,
                Author = AgentVersionAuthor.Person,
                Reason = "Prova",
                CreatedAt = Now,
            });
            await db.SaveChangesAsync();
            return flow.Id;
        });

        var run = await RunAsync(workspace, await StartAsync(workspace, flowId));

        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.ExecutorMissing), (run.Status, run.StatusCode));
    }

    [PostgresFact]
    public async Task Run_TestOnly_DoesNothingOutside()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent, AgentAutonomy.TestOnly));
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Rossi", amount = 45 });
        Factory.Model.WillFinish(workspace.OrgId);

        var run = await RunAsync(workspace, runId);

        Assert.True(run.DryRun);
        Assert.Equal(AgentRunStatus.Done, run.Status);
        Assert.Equal(0, Factory.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Run_KeepsTheVersionItStartedWith()
    {
        var workspace = await SeedAsync();
        var flowId = await ActiveFlowAsync(workspace, OneConfirm);
        var runId = await StartAsync(workspace, flowId);
        await RunAsync(workspace, runId);
        await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentFlowService>().AddVersionAsync(
            workspace.OrgId, workspace.OwnerId, flowId,
            new AgentVersionDraft(Casazen.Core.Agents.Models.AgentFlowDefinition.Parse(Json(OneConfirm.Replace("Procedo?", "Procedo davvero?", StringComparison.Ordinal))), "Domanda nuova", 1),
            CancellationToken.None));

        Assert.Equal(AgentAnswerResult.Answered, await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve));
        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.Done, 1), (run.Status, run.FlowVersionNumber));
    }

    [PostgresFact]
    public async Task Run_FlowPaused_StopsWhereItIsAndGoesOnWhenActiveAgain()
    {
        var workspace = await SeedAsync();
        var flowId = await ActiveFlowAsync(workspace, OneAgent);
        var runId = await StartAsync(workspace, flowId);
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Rossi", amount = 45 });
        await TickAsync(workspace, runId);
        await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentFlowService>().PauseAsync(workspace.OrgId, workspace.OwnerId, flowId, CancellationToken.None));

        var frozen = await RunAsync(workspace, runId);
        Assert.Equal(AgentRunStatus.Running, frozen.Status);
        Assert.Equal(0, Factory.Probe.OrdersOf(workspace.OrgId));

        await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentFlowService>().ActivateAsync(workspace.OrgId, workspace.OwnerId, flowId, CancellationToken.None));
        Factory.Model.WillFinish(workspace.OrgId);
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, runId)).Status);
        Assert.Equal(1, Factory.Probe.OrdersOf(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Sweep_RunParkedAfterItsFlowStartedAgain_GoesOn_AndTheOneOfAPausedFlowStaysParked()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneConfirm));
        var other = await SeedAsync();
        var pausedFlowId = await ActiveFlowAsync(other, OneConfirm);
        var parkedId = await StartAsync(other, pausedFlowId);
        await InOrgAsync(other.OrgId, services => services.GetRequiredService<IAgentFlowService>().PauseAsync(other.OrgId, other.OwnerId, pausedFlowId, CancellationToken.None));
        await TickAsync(other, parkedId);
        // What a step that had read the paused flow leaves, when the restart has already looked for the parked runs.
        await Factory.WithDbAsync(db => db.AgentRuns.IgnoreQueryFilters().Where(run => run.Id == runId)
            .ExecuteUpdateAsync(set => set.SetProperty(run => run.NextStepAt, (DateTime?)null).SetProperty(run => run.StatusCode, AgentReasons.FlowPaused)));

        await SweepAsync();

        Assert.Equal((AgentRunStatus.Running, null), ((await FindRunAsync(parkedId)).Status, (await FindRunAsync(parkedId)).NextStepAt));
        Assert.NotNull((await FindRunAsync(runId)).NextStepAt);
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, runId)).Status);
    }

    [PostgresFact]
    public async Task Run_BookingCancelled_Stops()
    {
        var workspace = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        await Factory.WithDbAsync(async db =>
        {
            (await db.Bookings.IgnoreQueryFilters().SingleAsync(b => b.Id == workspace.Booking.Id)).Status = BookingStatus.Cancelled;
            await db.SaveChangesAsync();
        });

        var run = await RunAsync(workspace, runId);

        Assert.Equal((AgentRunStatus.Cancelled, AgentReasons.SubjectGone), (run.Status, run.StatusCode));
    }

    [PostgresFact]
    public async Task Run_ModelWithoutCreditOrProvider_GoesToAPerson()
    {
        var workspace = await SeedAsync();
        var flowId = await ActiveFlowAsync(workspace, OneAgent);
        var first = await StartAsync(workspace, flowId);
        Factory.Model.WillAnswer(workspace.OrgId, AgentModelReplyKind.OutOfCredit);
        Assert.Equal(AgentReasons.AiOutOfCredit, (await RunAsync(workspace, first)).StatusCode);

        var second = await StartAsync(workspace, flowId);
        Factory.Model.WillAnswer(workspace.OrgId, AgentModelReplyKind.Unavailable, configured: false);
        Assert.Equal(AgentReasons.AiUnavailable, (await RunAsync(workspace, second)).StatusCode);
    }

    // A flow on trial writes nothing, and asks the AI as much as one that works.
    [PostgresFact]
    public async Task Run_OfAFlowOnTrial_CountsInTheTokensOfTheDay()
    {
        var workspace = await SeedAsync();
        var flowId = await ActiveFlowAsync(workspace, OneAgent, AgentAutonomy.TestOnly);
        Factory.Model.WillFinish(workspace.OrgId);
        var before = await RunAsync(workspace, await StartAsync(workspace, flowId));
        await Factory.WithDbAsync(db => db.AgentRuns.IgnoreQueryFilters().Where(run => run.Id == before.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(run => run.TokensUsed, new AgentEngineOptions().MaxFlowTokensPerDay)));

        var stopped = await RunAsync(workspace, await StartAsync(workspace, flowId));

        Assert.True(before.DryRun);
        Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.FlowDayLimit, 0), (stopped.Status, stopped.StatusCode, stopped.AiDecisions));
    }

    [PostgresFact]
    public async Task Tokens_AreKeptByTheDay_AndTheMonthIsTheSumOfItsDays()
    {
        var workspace = await SeedAsync();
        var today = Casazen.Core.Utilities.RomeCalendar.TodayInRomeAsDateOnly(Factory.Clock);
        var month = new DateOnly(today.Year, today.Month, 1);
        await Factory.WithDbAsync(async db =>
        {
            // A row of when the ledger was kept by the month, on the first day of this one, and a row of last month.
            db.AgentTokenUsages.Add(new AgentTokenUsage { OrgId = workspace.OrgId, Period = month, Purpose = AgentTokenPurposes.Updates, Tokens = 1_000 });
            db.AgentTokenUsages.Add(new AgentTokenUsage { OrgId = workspace.OrgId, Period = month.AddDays(-1), Purpose = AgentTokenPurposes.Updates, Tokens = 7 });
            await db.SaveChangesAsync();
        });

        await InOrgAsync(workspace.OrgId, async services =>
        {
            await services.GetRequiredService<IAgentTokenLedger>().RecordAsync(workspace.OrgId, AgentTokenPurposes.Updates, 30, CancellationToken.None);
            await services.GetRequiredService<IAgentTokenLedger>().RecordAsync(workspace.OrgId, AgentTokenPurposes.Agents, 5, CancellationToken.None);
            return true;
        });

        var view = await InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAgentSettingsService>().ViewAsync(workspace.OrgId, CancellationToken.None));
        await Factory.WithDbAsync(async db => Assert.Equal(
            today == month ? 1_030 : 30,
            (await db.AgentTokenUsages.IgnoreQueryFilters().SingleAsync(usage => usage.OrgId == workspace.OrgId && usage.Period == today && usage.Purpose == AgentTokenPurposes.Updates)).Tokens));
        Assert.Equal((5, 1_030), (view.Credit.Agents, view.Credit.Updates));
    }

    [PostgresFact]
    public async Task Tokens_TwoRecordsTogether_AddUp()
    {
        var workspace = await SeedAsync();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => InOrgAsync(workspace.OrgId, async services =>
        {
            await services.GetRequiredService<IAgentTokenLedger>().RecordAsync(workspace.OrgId, AgentTokenPurposes.Agents, 25, CancellationToken.None);
            return true;
        })));

        await Factory.WithDbAsync(async db => Assert.Equal(200, (await db.AgentTokenUsages.IgnoreQueryFilters().SingleAsync(u => u.OrgId == workspace.OrgId)).Tokens));
    }

    private static Casazen.Core.Agents.Models.AgentRunState AgentStateOf(string json) =>
        JsonSerializer.Deserialize<Casazen.Core.Agents.Models.AgentRunState>(json, Casazen.Core.Agents.Models.AgentJson.Options)!;
}
