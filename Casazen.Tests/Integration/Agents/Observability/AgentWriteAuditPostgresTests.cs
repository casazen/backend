using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Observability;

/// <summary>The guard of the tools stops these writes. Here they are put in the database as if it had not.</summary>
public class AgentWriteAuditPostgresTests(AgentObservabilityFactory factory) : AgentObservabilityTestBase(factory)
{
    private const string AlwaysAsks = """
        {
          "schema": 2,
          "goal": { "text": "La casa è pronta", "checks": ["steps.completed"] },
          "steps": [{ "key": "lavoro", "kind": "agent", "agentName": "Pulizie", "tools": ["test.look", "test.order"] }],
          "loop": { "kind": "delegated", "maxAiDecisions": 10, "maxRevisions": 1, "onTransientError": "retryOnce", "onFailure": "handOver" },
          "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" },
          "ask": ["test.order"]
        }
        """;

    [PostgresFact]
    public async Task Writes_InsideTheFlow_AreNotAccused()
    {
        var workspace = await SeedAsync();
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Mario", amount = 40 });
        Factory.Model.WillFinish(workspace.OrgId);
        var run = await RunAsync(workspace, await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent)));
        Assert.Equal((AgentRunStatus.Done, 1), (run.Status, Factory.Probe.OrdersOf(workspace.OrgId)));

        await LookAsync();

        var written = Assert.Single(await WritesAsync(workspace.OrgId));
        Assert.Equal((null, true), (written.Violation, written.AuditedAt is not null));
    }

    [PostgresFact]
    public async Task Write_ApprovedByAPerson_IsNotAccused_AndWithoutTheYesItIs()
    {
        var workspace = await SeedAsync();
        var flow = await ActiveFlowAsync(workspace, AlwaysAsks);
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Mario", amount = 40 });
        var runId = await StartAsync(workspace, flow);
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, runId)).Status);
        Assert.Equal(0, Factory.Probe.OrdersOf(workspace.OrgId));
        Factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        Factory.Clock.Advance(TimeSpan.FromMinutes(1));
        Factory.Model.WillFinish(workspace.OrgId);
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, runId)).Status);
        Assert.Equal(1, Factory.Probe.OrdersOf(workspace.OrgId));

        var silent = await AddRunAsync(workspace, flow, _ => { });
        await AddWriteAsync(workspace, silent.Id, "test.order");
        await LookAsync();

        var writes = await WritesAsync(workspace.OrgId);
        Assert.Null(writes.Single(write => write.RunId == runId).Violation);
        Assert.Equal(AgentViolations.WithoutYes, writes.Single(write => write.RunId == silent.Id).Violation);
        await AlertIsOpenAsync(1);
    }

    [PostgresFact]
    public async Task Writes_OfATestRun_OrWithAToolTheFlowDoesNotHave_AreFoundOnce()
    {
        var workspace = await SeedAsync();
        var flow = await ActiveFlowAsync(workspace, OneAgent);
        var rehearsal = await AddRunAsync(workspace, flow, run => run.DryRun = true);
        var real = await AddRunAsync(workspace, flow, _ => { });
        var tested = await AddWriteAsync(workspace, rehearsal.Id, "test.order");
        var foreign = await AddWriteAsync(workspace, real.Id, "payments.send");
        var refused = await AddWriteAsync(workspace, real.Id, "payments.send", AgentStepOutcome.Rejected);
        var underWay = await AddWriteAsync(workspace, real.Id, "payments.refund", outcome: null);
        var byHand = await AddWriteAsync(workspace, runId: null, "test.order");

        await LookAsync();

        var writes = (await WritesAsync(workspace.OrgId)).ToDictionary(write => write.Id);
        Assert.Equal(
            (AgentViolations.TestRun, AgentViolations.NotInFlow, null, null, null),
            (writes[tested.Id].Violation, writes[foreign.Id].Violation, writes[refused.Id].Violation, writes[underWay.Id].Violation, writes[byHand.Id].Violation));
        Assert.Null(writes[underWay.Id].AuditedAt);
        await AlertIsOpenAsync(2);

        // A write that never says how it ended may have acted: after a while it is judged as it is.
        Factory.Clock.Advance(TimeSpan.FromMinutes(20));
        await LookAsync();
        Assert.Equal(AgentViolations.NotInFlow, (await WritesAsync(workspace.OrgId)).Single(write => write.Id == underWay.Id).Violation);
        await AlertIsOpenAsync(3);
    }

    private async Task AlertIsOpenAsync(int count) => await Factory.WithDbAsync(async db =>
        Assert.Equal(count, (await db.AgentAlerts.AsNoTracking().SingleAsync(alert => alert.Kind == AgentAlertKind.OutOfLimits && alert.ClosedAt == null)).Count));

    private async Task<List<AgentToolExecution>> WritesAsync(Guid orgId)
    {
        List<AgentToolExecution> writes = [];
        await Factory.WithDbAsync(async db => writes = await db.AgentToolExecutions.IgnoreQueryFilters().AsNoTracking().Where(write => write.OrgId == orgId).ToListAsync());
        return writes;
    }
}
