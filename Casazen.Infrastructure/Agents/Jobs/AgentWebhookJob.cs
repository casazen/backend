using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Hangfire;

namespace Casazen.Infrastructure.Agents.Jobs;

/// <summary>One call that came from outside becomes one run. While the flow works on the same case it comes back every minute.</summary>
public sealed class AgentWebhookJob(IAgentWebhookInbox inbox, IBackgroundTenantScope tenant, IFeatureFlags featureFlags, IBackgroundJobClient jobs)
{
    private static readonly TimeSpan Turn = TimeSpan.FromMinutes(1);

    [AutomaticRetry(Attempts = 5)]
    public async Task DeliverAsync(Guid orgId, Guid arrivalId, CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AgentWebhooks))
            return;

        tenant.EnterOrg(orgId);
        using var credit = AiCreditScope.Enter(orgId);
        if (!await inbox.DeliverAsync(orgId, arrivalId, ct))
            jobs.Schedule<AgentWebhookJob>(job => job.DeliverAsync(orgId, arrivalId, CancellationToken.None), Turn);
    }
}
