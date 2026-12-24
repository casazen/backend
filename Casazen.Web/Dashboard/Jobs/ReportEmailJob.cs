using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Utilities;
using Casazen.Web.BackgroundJobs;
using Hangfire;

namespace Casazen.Web.Dashboard.Jobs;

public sealed class ReportEmailJob(IReportEmailService reportEmails, IBackgroundJobClient jobs, TimeProvider? timeProvider = null)
{
    public const string RecurringJobId = "report-email";

    // The later run recovers a delivery whose job was lost while the provider still remembers its key.
    public const string Cron = "20 7,13 * * *";

    public const int MaxAttempts = 5;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public async Task OpenDueAsync(CancellationToken cancellationToken)
    {
        foreach (var deliveryId in await reportEmails.OpenDueDeliveriesAsync(_clock.TodayInRomeAsDateOnly(), cancellationToken))
            jobs.Enqueue<ReportEmailJob>(job => job.DeliverAsync(deliveryId, CancellationToken.None));
    }

    [AutomaticRetry(Attempts = MaxAttempts, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public Task DeliverAsync(Guid deliveryId, CancellationToken cancellationToken) => reportEmails.DeliverAsync(deliveryId, cancellationToken);
}
