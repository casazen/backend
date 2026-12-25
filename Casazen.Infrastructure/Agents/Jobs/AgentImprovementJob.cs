using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Improvement;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Jobs;

/// <summary>
/// Every night, one job for each organization: the lessons and the versions to propose. Every hour the versions just accepted are looked at, because one that does harm must not wait
/// for the night.
/// </summary>
public sealed class AgentImprovementJob(
    AppDbContext db, AgentImprover improver, AgentImprovementObserver observer, IBackgroundTenantScope tenant, IFeatureFlags featureFlags, IConfiguration configuration, IBackgroundJobClient jobs,
    ILogger<AgentImprovementJob> logger)
{
    public const string RecurringJobId = "agent-improvement";
    public const string Cron = "10 3 * * *";

    public const string ObservationJobId = "agent-improvement-observation";
    public const string ObservationCron = "47 * * * *";

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AgentImprovement))
            return;

        var orgIds = await db.AgentFlows.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(flow => flow.DeletedAt == null).Select(flow => flow.OrgId).Distinct().ToListAsync(ct);
        foreach (var orgId in orgIds)
            jobs.Enqueue<AgentImprovementJob>(job => job.ImproveAsync(orgId, CancellationToken.None));
    }

    // Trying again would pay for the same trials again: what was left is done the next night.
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task ImproveAsync(Guid orgId, CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AgentImprovement) || !await CommercialModuleAccess.HasAsync(db, orgId, CommercialAddon.Ai, configuration, ct))
            return;

        tenant.EnterOrg(orgId);
        using var credit = AiCreditScope.Enter(orgId);
        await improver.ImproveAsync(orgId, ct);
    }

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task ObserveAsync(CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AgentImprovement))
            return;

        var orgIds = await db.AgentCandidates.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(candidate => candidate.Status == AgentCandidateStatus.Applied && candidate.ObserveUntil != null).Select(candidate => candidate.OrgId).Distinct().ToListAsync(ct);
        foreach (var orgId in orgIds)
            jobs.Enqueue<AgentImprovementJob>(job => job.ObserveOrgAsync(orgId, CancellationToken.None));
        if (orgIds.Count > 0)
            logger.LogInformation("The versions accepted in {Orgs} organizations are under observation", orgIds.Count);
    }

    [AutomaticRetry(Attempts = 2, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task ObserveOrgAsync(Guid orgId, CancellationToken ct)
    {
        tenant.EnterOrg(orgId);
        await observer.ObserveAsync(orgId, ct);
    }
}
