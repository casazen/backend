using Casazen.Infrastructure.SiteProfile.Services.SearchConsole;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

public sealed class BingDiscoveryJob(BingDiscovery report)
{
    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    [AutomaticRetry(Attempts = 0)]
    public Task ExecuteAsync(CancellationToken cancellationToken) => report.SyncAsync(cancellationToken);
}
