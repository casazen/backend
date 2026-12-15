using Casazen.Core.Features;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Hangfire;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Jobs;

/// <summary>
/// Runs <see cref="OctorateListingAutoSync"/> over the listings CasaZen manages on Octorate every 10 minutes, and once for a listing right after it is
/// linked. Behind <c>Features:OctorateConnector</c> (the registration removes it while the flag is off).
/// </summary>
public class OctorateListingAutoSyncJob(
    AppDbContext db,
    OctorateListingAutoSync sync,
    IHostEnvironment hostEnvironment,
    IFeatureFlags featureFlags,
    ILogger<OctorateListingAutoSyncJob> logger)
{
    public const string RecurringJobId = "octorate-listing-auto-sync";

    public const string Cron = "*/10 * * * *";

    public const int LockTimeoutSeconds = 60;

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    [DisableConcurrentExecution(timeoutInSeconds: LockTimeoutSeconds)]
    public Task ExecuteAsync(CancellationToken cancellationToken) => RunAsync(null, null, cancellationToken);

    [AutomaticRetry(Attempts = 3)]
    [DisableConcurrentExecution(timeoutInSeconds: LockTimeoutSeconds)]
    public Task ExecutePropertyAsync(Guid orgId, Guid propertyId, CancellationToken cancellationToken) =>
        RunAsync(orgId, propertyId, cancellationToken);

    private async Task RunAsync(Guid? orgId, Guid? propertyId, CancellationToken ct)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.OctorateConnector))
            return;

        var targets = await OctorateListingAutoSync.ManagedTargetsAsync(db, OctorateEnvironments.Of(hostEnvironment), ct, orgId, propertyId);
        var (done, failed) = await ListingJobRuns.RunAsync(
            targets,
            async (org, property) =>
            {
                // One property's failed save must not be retried by the next property's.
                db.ChangeTracker.Clear();
                await sync.SyncAsync(org, property, ct);
            },
            logger,
            RecurringJobId,
            ct);
        logger.LogInformation("Octorate listing auto sync: {Properties} properties checked, {Failed} failed", done, failed);
    }
}
