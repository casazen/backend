using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Jobs;

// The flags are asked again: a job queued before they were turned off sends nothing. One job per org at a time, so two requests count the
// e-mails of the day one after the other; a retry sends nothing twice, because an address already asked is refused by the send itself.
public class MarketingGroupConfirmationJob(
    IServiceScopeFactory scopeFactory,
    IFeatureFlags featureFlags,
    ILogger<MarketingGroupConfirmationJob> logger)
{
    [AutomaticRetry(Attempts = 3, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    [DisableConcurrentExecution("MarketingGroupConfirmationJob:{0}", 600)]
    public async Task ExecuteAsync(Guid orgId, Guid[] contactIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contactIds);

        if (!featureFlags.IsEnabled(FeatureFlags.CrmMarketing)
            || !featureFlags.IsEnabled(FeatureFlags.MarketingAudienceInsights)
            || !featureFlags.IsEnabled(FeatureFlags.MarketingImportConfirmation))
        {
            logger.LogInformation("Confirmation of the group members of org {OrgId} skipped: the feature is off", orgId);
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        var queued = await scope.ServiceProvider.GetRequiredService<MarketingGroupConfirmationService>()
            .SendAsync(orgId, contactIds, cancellationToken);
        logger.LogInformation(
            "Confirmation of the group members of org {OrgId}: {Queued} of {Count} e-mails queued", orgId, queued, contactIds.Length);
    }
}
