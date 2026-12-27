using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Messages;

/// <summary>A message a run wrote says which agent wrote it, and only to the organization of the run.</summary>
public class MessageHubAgentTests : IAsyncLifetime
{
    private const string Flow = "Risposte agli ospiti TEST";
    private const int WrittenAgo = 700;

    private readonly AppDbContext _db = HostScopeScenario.NewInMemoryDb();
    private MessageHubWorld _world = null!;

    public async Task InitializeAsync() => _world = await MessageHubTestKit.SeedAsync(_db);

    public Task DisposeAsync() => _db.DisposeAsync().AsTask();

    [Fact]
    public async Task Thread_MessageOfARun_NamesTheAgentAtWorkWhenItWasWritten()
    {
        var run = await RunAsync(
            _world.Scope.OrgId,
            Line(1, "Prenotazioni", WrittenAgo + 40, endedAgo: WrittenAgo + 30),
            Line(2, "Ospiti", WrittenAgo + 20, endedAgo: WrittenAgo - 10),
            Line(3, "Pulizie", WrittenAgo - 50));
        await WrittenByAsync(run);

        Assert.Equal(new MessageHubAgent("Ospiti", run), await AgentAsync());
    }

    [Fact]
    public async Task Thread_MessageAScriptWroteOnceTheAgentHadEnded_NamesTheFlow()
    {
        var run = await RunAsync(
            _world.Scope.OrgId,
            Line(1, "Ospiti", WrittenAgo + 20, endedAgo: WrittenAgo + 10),
            Line(2, null, WrittenAgo + 5, AgentStepKind.Script));
        await WrittenByAsync(run);

        Assert.Equal(new MessageHubAgent(Flow, run), await AgentAsync());
    }

    [Fact]
    public async Task Thread_TwoAgentsStartedAtTheSameMoment_NamesTheLater()
    {
        var run = await RunAsync(_world.Scope.OrgId, Line(1, "Ospiti", WrittenAgo), Line(2, "Pulizie", WrittenAgo));
        await WrittenByAsync(run);

        Assert.Equal(new MessageHubAgent("Pulizie", run), await AgentAsync());
    }

    [Fact]
    public async Task Thread_MessageOfARunWithoutAgents_NamesTheFlow()
    {
        var run = await RunAsync(_world.Scope.OrgId, Line(1, null, WrittenAgo + 20, AgentStepKind.Script), Line(2, "Verifica", WrittenAgo + 10, AgentStepKind.Check));
        await WrittenByAsync(run);

        Assert.Equal(new MessageHubAgent(Flow, run), await AgentAsync());
    }

    [Fact]
    public async Task Thread_MessageOfARemovedFlow_KeepsItsAgent()
    {
        var run = await RunAsync(_world.Scope.OrgId, Line(1, "Ospiti", WrittenAgo + 20));
        (await _db.AgentFlows.SingleAsync()).DeletedAt = MessageHubTestKit.Ago(10);
        await WrittenByAsync(run);

        Assert.Equal(new MessageHubAgent("Ospiti", run), await AgentAsync());
    }

    [Fact]
    public async Task Thread_RunOfAnotherOrganization_NamesNobody()
    {
        await WrittenByAsync(await RunAsync(_world.Scope.OtherOrgId, Line(1, "Ospiti", WrittenAgo + 20)));

        Assert.Null(await AgentAsync());
    }

    [Fact]
    public async Task Thread_RunThatIsGone_NamesNobody()
    {
        await RunAsync(_world.Scope.OrgId, Line(1, "Ospiti", WrittenAgo + 20));
        await WrittenByAsync(Guid.NewGuid());

        Assert.Null(await AgentAsync());
    }

    [Fact]
    public async Task Thread_WithTheFlowsOff_NamesNobody()
    {
        await WrittenByAsync(await RunAsync(_world.Scope.OrgId, Line(1, "Ospiti", WrittenAgo + 20)));

        Assert.Null(await AgentAsync(new TestFeatureFlags()));
    }

    [Fact]
    public async Task Thread_MessagesNoRunWrote_NameNobody()
    {
        await RunAsync(_world.Scope.OrgId, Line(1, "Ospiti", WrittenAgo + 20));

        var thread = await MessageHubTestKit.Service(_db, flags: new TestFeatureFlags(FeatureFlags.AgentEngine))
            .GetThreadAsync(_world.Scope.OrgWide, MessageThreadKey.ForOta(_world.GrantedReservation.Id), includeAmounts: false);

        Assert.All(thread.Messages, message => Assert.Null(message.Agent));
    }

    private static AgentStep Line(int number, string? agent, int startedAgo, AgentStepKind kind = AgentStepKind.Agent, int? endedAgo = null) => new()
    {
        Number = number,
        AgentName = agent,
        Kind = kind,
        StepKey = $"passo-{number}",
        IdempotencyKey = $"test:{Guid.NewGuid():N}",
        StartedAt = MessageHubTestKit.Ago(startedAgo),
        CompletedAt = endedAgo is { } ended ? MessageHubTestKit.Ago(ended) : null,
    };

    private async Task<Guid> RunAsync(Guid orgId, params AgentStep[] lines)
    {
        var flow = new AgentFlow { OrgId = orgId, Name = Flow, NormalizedName = AgentFlow.NormalizeName(Flow) };
        var run = new AgentRun { OrgId = orgId, FlowId = flow.Id, TriggerKey = $"test:{Guid.NewGuid():N}", StartedAt = MessageHubTestKit.Ago(WrittenAgo + 30) };
        foreach (var line in lines)
            (line.OrgId, line.RunId) = (orgId, run.Id);
        _db.AgentFlows.Add(flow);
        _db.AgentRuns.Add(run);
        _db.AgentSteps.AddRange(lines);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return run.Id;
    }

    private async Task WrittenByAsync(Guid runId)
    {
        (await _db.OtaMessages.SingleAsync(message => message.ThreadId == _world.GrantedReservation.Id && message.Origin == MessageOrigin.Assistant)).AgentRunId = runId;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task<MessageHubAgent?> AgentAsync(IFeatureFlags? flags = null)
    {
        var thread = await MessageHubTestKit.Service(_db, flags: flags ?? new TestFeatureFlags(FeatureFlags.AgentEngine))
            .GetThreadAsync(_world.Scope.OrgWide, MessageThreadKey.ForOta(_world.GrantedReservation.Id), includeAmounts: false);
        return Assert.Single(thread.Messages, message => message.Origin == MessageOrigin.Assistant).Agent;
    }
}
