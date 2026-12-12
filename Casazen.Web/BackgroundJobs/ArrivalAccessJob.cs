using Casazen.Infrastructure.Services;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

public sealed class ArrivalAccessJob(ArrivalAccessDelivery delivery)
{
    public const string RecurringJobId = "arrival-access-delivery";

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    [DisableConcurrentExecution(JobLockTimeouts.FrequentSeconds)]
    public Task ExecuteAsync(CancellationToken ct) => delivery.RunAsync(ct);
}
