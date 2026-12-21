using Casazen.Infrastructure.Push;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

/// <summary>
/// Reads the Expo receipts of the pushes sent at least 15 minutes ago, removes the devices Expo reports as
/// <c>DeviceNotRegistered</c>, logs the other errors and purges the old delivery rows (MO-04, A6-29). Context:
/// <c>docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura</c>, <c>docs/documentazione-tecnica.md#15-applicazione-mobile-e-notifiche</c>.
/// </summary>
public class PushReceiptsJob(PushReceiptService receiptService)
{
    public const string RecurringJobId = "push-receipts";

    public const string Cron = "*/15 * * * *";

    [DisableConcurrentExecution(JobLockTimeouts.FrequentSeconds)]
    public async Task ExecuteAsync(CancellationToken cancellationToken) =>
        await receiptService.CheckReceiptsAsync(cancellationToken);
}
