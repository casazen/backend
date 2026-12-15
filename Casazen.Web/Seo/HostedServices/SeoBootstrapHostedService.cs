using System.Globalization;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Web.BackgroundJobs;
using Casazen.Web.Configuration;
using Hangfire;
using Hangfire.Storage;
using Microsoft.Extensions.Options;

namespace Casazen.Web.HostedServices;

/// <summary>
/// Seeds SEO pages on first deploy, as <b>drafts</b> waiting for the review in the admin dashboard (SE-01: never
/// published automatically). The generation is queued <b>once per
/// environment</b> (A8-26): under a Hangfire distributed lock, so several replicas starting together queue it once,
/// and with a marker in the Hangfire storage of this environment, so a failed or empty generation is not queued
/// (and paid) again at every deploy. Rerun it from the admin SEO dashboard ("Genera"); context
/// <c>docs/documentazione-tecnica.md#14-routine-ai-e-funzioni-generative</c>.
/// </summary>
public class SeoBootstrapHostedService(
    IServiceProvider serviceProvider,
    IOptions<SeoBootstrapOptions> options,
    ILogger<SeoBootstrapHostedService> logger) : IHostedService
{
    public const string MarkerKey = "casazen:seo-bootstrap";

    public const string EnqueuedAtField = "EnqueuedAt";

    public const string JobIdField = "JobId";

    private const string LockResource = "casazen:seo-bootstrap:lock";

    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(15);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.BootstrapOnStartup)
            return;

        var storage = serviceProvider.GetService<JobStorage>();
        if (storage is null)
        {
            logger.LogInformation("SEO bootstrap skipped: Hangfire is not configured");
            return;
        }

        try
        {
            using var connection = storage.GetConnection();
            using var distributedLock = connection.AcquireDistributedLock(LockResource, LockTimeout);

            var marker = connection.GetAllEntriesFromHash(MarkerKey);
            if (marker is not null && marker.TryGetValue(EnqueuedAtField, out var enqueuedAt))
            {
                logger.LogInformation("SEO bootstrap skipped: already queued on {EnqueuedAt}", enqueuedAt);
                return;
            }

            await using var scope = serviceProvider.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<ISeoContentRepository>();
            var existingCount = await repository.CountAllPagesAsync(cancellationToken);
            if (existingCount > 0)
            {
                logger.LogInformation("SEO bootstrap skipped: {Count} pages already exist", existingCount);
                return;
            }

            // The pilot comuni come from the official ISTAT list: without it there is nothing to generate, and no marker
            // is written, so the next start tries again once the list is imported (docs/documentazione-tecnica.md#8-adempimenti-imposta-e-archivio).
            var comuneCatalog = scope.ServiceProvider.GetRequiredService<ISeoComuneCatalog>();
            IReadOnlyList<string> codes = (await comuneCatalog.GetPilotsAsync(cancellationToken)).Select(c => c.Code).ToList();
            if (codes.Count == 0)
            {
                logger.LogWarning("SEO bootstrap skipped: the official ISTAT comuni list is not imported (docs/documentazione-tecnica.md#8-adempimenti-imposta-e-archivio)");
                return;
            }

            var jobClient = scope.ServiceProvider.GetRequiredService<IBackgroundJobClient>();
            var jobId = jobClient.Enqueue<SeoPageGenerationJob>(job => job.ExecuteAsync(codes));

            connection.SetRangeInHash(MarkerKey,
            [
                new KeyValuePair<string, string>(EnqueuedAtField, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>(JobIdField, jobId ?? string.Empty),
            ]);
            logger.LogInformation("SEO bootstrap: queued generation for {Count} comuni (job {JobId})", codes.Count, jobId);
        }
        catch (DistributedLockTimeoutException)
        {
            logger.LogInformation("SEO bootstrap skipped: another instance holds the bootstrap lock");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
