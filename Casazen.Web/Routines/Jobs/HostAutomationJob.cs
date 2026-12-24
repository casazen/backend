using Casazen.Core.Multitenancy;
using Casazen.Core.Routines.Contracts;
using Casazen.Web.BackgroundJobs;
using Hangfire;

namespace Casazen.Web.Routines.Jobs;

public sealed class HostAutomationJob(IServiceScopeFactory scopes, ILogger<HostAutomationJob> logger)
{
    public const string RecurringJobId = "host-automations";

    public const string Cron = "*/15 * * * *";

    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        using var read = scopes.CreateScope();
        foreach (var orgId in await read.ServiceProvider.GetRequiredService<IHostAutomationService>().ActiveOrgsAsync(ct))
        {
            using var item = scopes.CreateScope();
            item.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
            try
            {
                await item.ServiceProvider.GetRequiredService<IHostAutomationService>().RunDueAsync(orgId, ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogError(error, "The automations of org {OrgId} could not run", orgId);
            }
        }
    }
}
