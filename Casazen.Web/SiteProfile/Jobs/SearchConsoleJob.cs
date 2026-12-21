using Casazen.Core.SiteProfile.Contracts;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

public sealed class SearchConsoleJob(ISearchConsoleReport report)
{
    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    [AutomaticRetry(Attempts = 0)]
    public Task ExecuteAsync(CancellationToken cancellationToken) => report.SynchronizeAsync(cancellationToken);
}
