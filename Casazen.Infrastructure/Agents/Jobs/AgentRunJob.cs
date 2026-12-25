using Casazen.Core.Agents.Contracts;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Hangfire;

namespace Casazen.Infrastructure.Agents.Jobs;

/// <summary>One step of one run. The engine plans the next one: a job that dies loses at most the step it was doing, which starts again with the same key.</summary>
public sealed class AgentRunJob(IAgentRunEngine engine, IBackgroundTenantScope tenant, IBackgroundJobClient jobs)
{
    private static readonly TimeSpan BusyWait = TimeSpan.FromSeconds(15);

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task RunAsync(Guid orgId, Guid runId, CancellationToken ct)
    {
        tenant.EnterOrg(orgId);
        using var credit = AiCreditScope.Enter(orgId);
        if (await engine.TickAsync(runId, ct) == AgentTickResult.Busy)
            jobs.Schedule<AgentRunJob>(job => job.RunAsync(orgId, runId, CancellationToken.None), BusyWait);
    }
}
