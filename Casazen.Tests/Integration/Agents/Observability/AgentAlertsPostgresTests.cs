using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Observability;

public class AgentAlertsPostgresTests(AgentObservabilityFactory factory) : AgentObservabilityTestBase(factory)
{
    [PostgresFact]
    public async Task Problem_ThatLasts_IsOneAlertToldOnce_ThatClosesByItself()
    {
        var workspace = await SeedAsync();
        var told = Observed.Notifications.Pushes.Count;
        await ProviderFailsAsync(workspace);

        await LookAsync();
        Factory.Clock.Advance(TimeSpan.FromMinutes(5));
        await LookAsync();

        var alert = Assert.Single(await OpenAsync());
        Assert.Equal((AgentAlertKind.ProviderDown, 4), (alert.Kind, alert.Count));
        Assert.True(alert.LastAt > alert.OpenedAt);
        var push = Assert.Single(Observed.Notifications.Pushes.Skip(told));
        Assert.Equal((PushAudience.PlatformStaff(alert.Id), AgentNotificationTypes.StaffAlert), (push.Audience, push.Payload.Type));

        // The provider is back, but not for long enough: a problem that comes and goes is one problem.
        Factory.Clock.Advance(TimeSpan.FromMinutes(9.5));
        await AddCallsAsync(workspace.OrgId, 5);
        await LookAsync();
        Assert.Equal((alert.Id, alert.LastAt), Assert.Single(await OpenAsync()) is { } same ? (same.Id, same.LastAt) : default);

        Factory.Clock.Advance(TimeSpan.FromMinutes(30));
        await LookAsync();
        Assert.Empty(await OpenAsync());
        Assert.Single(Observed.Notifications.Pushes.Skip(told));

        await ProviderFailsAsync(workspace);
        await LookAsync();
        Assert.NotEqual(alert.Id, Assert.Single(await OpenAsync()).Id);
        Assert.Equal(2, Observed.Notifications.Pushes.Skip(told).Count());
        await QuietAsync();
    }

    [PostgresFact]
    public async Task Problem_SeenByTwoProcessesAtOnce_IsOneAlertToldOnce()
    {
        var workspace = await SeedAsync();
        var told = Observed.Notifications.Pushes.Count;
        await ProviderFailsAsync(workspace);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => LookAsync()));

        Assert.Single(await OpenAsync());
        Assert.Single(Observed.Notifications.Pushes.Skip(told));
        await QuietAsync();
    }

    [PostgresFact]
    public async Task FewErrors_OrFewRuns_AreNotAProblem()
    {
        var workspace = await SeedAsync();
        var flow = await ActiveFlowAsync(workspace, OneAgent);
        await ProviderFailsAsync(workspace, 2);
        await AddRunAsync(workspace, flow, run => (run.Status, run.StatusCode) = (AgentRunStatus.Failed, AgentReasons.StepError));

        await LookAsync();

        Assert.Empty(await OpenAsync());
    }

    [PostgresFact]
    public async Task ManyFailedRuns_StuckRuns_StrangeCost_EachOpensItsAlert()
    {
        var workspace = await SeedAsync();
        var flow = await ActiveFlowAsync(workspace, OneAgent);
        for (var i = 0; i < 5; i++)
            await AddRunAsync(workspace, flow, run => (run.Status, run.StatusCode) = (AgentRunStatus.HandedOver, i < 2 ? AgentReasons.StepError : "supplier.none_free"));
        await AddRunAsync(workspace, flow, run => (run.Status, run.EndedAt, run.NextStepAt) = (AgentRunStatus.Running, null, Now.AddHours(-1)));
        await AddCallsAsync(workspace.OrgId, 7, call => (call.Tokens, call.At) = (50_000, Now.AddDays(-3)));
        await AddCallsAsync(workspace.OrgId, 1, call => call.Tokens = 400_000);

        await LookAsync();

        Assert.Equal(
            [(AgentAlertKind.Failures, 2), (AgentAlertKind.Stuck, 1), (AgentAlertKind.Tokens, 400)],
            (await OpenAsync()).Select(alert => (alert.Kind, alert.Count)).Order());
        await Factory.WithDbAsync(db => db.AgentRuns.IgnoreQueryFilters().Where(run => run.OrgId == workspace.OrgId && run.EndedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(run => run.Status, AgentRunStatus.Cancelled).SetProperty(run => run.EndedAt, Now)));
        await QuietAsync();
    }

    [PostgresFact]
    public async Task FirstDayOfWork_IsNotAStrangeCost()
    {
        var workspace = await SeedAsync();
        await AddCallsAsync(workspace.OrgId, 1, call => call.Tokens = 400_000);

        await LookAsync();

        Assert.Empty(await OpenAsync());
    }

    [PostgresFact]
    public async Task OldCalls_AreForgotten()
    {
        var workspace = await SeedAsync();
        await AddCallsAsync(workspace.OrgId, 2, call => call.At = Now.AddDays(-91));
        await AddCallsAsync(workspace.OrgId, 1, call => call.At = Now.AddDays(-89));

        await LookAsync();

        await Factory.WithDbAsync(async db => Assert.Equal(1, await db.AgentCalls.IgnoreQueryFilters().CountAsync(call => call.OrgId == workspace.OrgId)));
    }

    [PostgresFact]
    public async Task FunctionOff_LooksAtNothing()
    {
        var workspace = await SeedAsync();
        await ProviderFailsAsync(workspace);

        await Observed.WithoutAsync(FeatureFlags.AgentObservability, LookAsync);

        Assert.Empty(await OpenAsync());
    }

    private Task ProviderFailsAsync(Workspace workspace, int times = 4) =>
        AddCallsAsync(workspace.OrgId, times, call => (call.Outcome, call.ReasonCode) = (AgentStepOutcome.Failed, AgentModelReasons.ProviderError));

    private async Task QuietAsync()
    {
        Factory.Clock.Advance(TimeSpan.FromDays(2));
        await LookAsync();
        Assert.Empty(await OpenAsync());
    }

    private async Task<List<AgentAlert>> OpenAsync()
    {
        List<AgentAlert> alerts = [];
        await Factory.WithDbAsync(async db => alerts = await db.AgentAlerts.AsNoTracking().Where(alert => alert.ClosedAt == null).ToListAsync());
        return alerts;
    }
}
