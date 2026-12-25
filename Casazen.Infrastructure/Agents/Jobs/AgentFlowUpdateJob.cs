using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Jobs;

/// <summary>Runs when the application starts, so right after a release, and then every hour for what was waiting: the credit, a service that did not answer, a flow turned on again.</summary>
public sealed class AgentFlowUpdateJob(IAgentFlowUpdater updater, IBackgroundTenantScope tenant, IFeatureFlags featureFlags, IBackgroundJobClient jobs, ILogger<AgentFlowUpdateJob> logger)
{
    public const string RecurringJobId = "agent-flow-updates";
    public const string Cron = "17 * * * *";

    [DisableConcurrentExecution(timeoutInSeconds: 60)]
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AgentFlowUpdates))
            return;

        foreach (var flow in await updater.BehindAsync(ct))
            jobs.Enqueue<AgentFlowUpdateJob>(job => job.UpdateAsync(flow.OrgId, flow.FlowId, CancellationToken.None));
    }

    [AutomaticRetry(Attempts = 2, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task UpdateAsync(Guid orgId, Guid flowId, CancellationToken ct)
    {
        tenant.EnterOrg(orgId);
        using var credit = AiCreditScope.Enter(orgId);
        var result = await updater.UpdateAsync(orgId, flowId, ct);
        logger.LogInformation("The update of agent flow {FlowId} in org {OrgId} ended with {Result}", flowId, orgId, result);
    }
}
