using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Cleaning.Services;
using Casazen.Web.BackgroundJobs;
using Hangfire;

namespace Casazen.Web.Cleaning.Jobs;

public sealed class UsualCleaningJob(IServiceScopeFactory scopes, ILogger<UsualCleaningJob> logger)
{
    public const string RecurringJobId = "usual-cleaning";

    public const string Cron = "35 * * * *";

    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        using var read = scopes.CreateScope();
        var stays = await read.ServiceProvider.GetRequiredService<UsualCleaningPlanner>().DueAsync(ct);
        foreach (var (orgId, bookingId) in stays)
        {
            using var item = scopes.CreateScope();
            item.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
            try
            {
                await item.ServiceProvider.GetRequiredService<ICleaningAutomationService>().CreateForStayAsync(orgId, bookingId, ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogError(error, "The usual cleaning of stay {BookingId} of org {OrgId} could not be planned", bookingId, orgId);
            }
        }
    }
}
