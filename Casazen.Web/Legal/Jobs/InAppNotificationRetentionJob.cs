using Casazen.Core.Services;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

/// <summary>
/// Daily retention of the in-app notifications (UI-12a): deletes the ones older than
/// <see cref="Casazen.Core.Entities.InAppNotificationLimits.RetentionDays"/> days, read or not, of every user and org. A row holds
/// a user id, a kind of event and the id of a booking or service request, no text and no name, but it is still data about a
/// person, so it does not outlive the feed it serves. Idempotent (one indexed delete).
/// Context: <c>docs/documentazione-tecnica.md#15-applicazione-mobile-e-notifiche</c>, <c>docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura</c>.
/// </summary>
public class InAppNotificationRetentionJob(IInAppNotificationService notifications, ILogger<InAppNotificationRetentionJob> logger)
{
    public const string RecurringJobId = "in-app-notification-retention";

    /// <summary>Every day at 03:45 UTC (the GDPR retention runs at 03:00, the SEO events at 03:30).</summary>
    public const string Cron = "45 3 * * *";

    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        var deleted = await notifications.PurgeExpiredAsync(cancellationToken);
        logger.LogInformation("In-app notification retention job done: {Deleted} notifications deleted", deleted);
    }
}
