using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Jobs;

/// <summary>
/// Sends the confirmation e-mails of the imported contacts a host asked for, under the tenant of their org. The flags are asked again: a job
/// queued before they were turned off sends nothing. A retry sends nothing twice: an address already asked is refused by the send itself.
/// </summary>
public class ImportedContactConfirmationJob(
    IServiceScopeFactory scopeFactory,
    IFeatureFlags featureFlags,
    ILogger<ImportedContactConfirmationJob> logger)
{
    [AutomaticRetry(Attempts = 3, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task ExecuteAsync(Guid orgId, Guid[] contactIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contactIds);

        if (!featureFlags.IsEnabled(FeatureFlags.CrmMarketing) || !featureFlags.IsEnabled(FeatureFlags.MarketingImportConfirmation))
        {
            logger.LogInformation("Confirmation of the imported contacts of org {OrgId} skipped: the feature is off", orgId);
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        var queued = await scope.ServiceProvider.GetRequiredService<ImportedContactConfirmationService>()
            .SendAsync(orgId, contactIds, cancellationToken);
        logger.LogInformation(
            "Confirmation of the imported contacts of org {OrgId}: {Queued} of {Count} e-mails queued", orgId, queued, contactIds.Length);
    }
}
