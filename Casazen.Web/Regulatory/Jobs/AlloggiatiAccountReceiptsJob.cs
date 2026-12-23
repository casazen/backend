using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Regulatory.External;
using Casazen.Web.BackgroundJobs;
using Hangfire;

namespace Casazen.Web.Regulatory.Jobs;

public sealed class AlloggiatiAccountReceiptsJob(IServiceScopeFactory scopes, ILogger<AlloggiatiAccountReceiptsJob> logger)
{
    public const string RecurringJobId = "alloggiati-account-receipts";

    // The portal closes the receipt of a day at midnight.
    public const string Cron = "40 6 * * *";

    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        using var read = scopes.CreateScope();
        var accounts = await read.ServiceProvider.GetRequiredService<AlloggiatiAccountReceipts>().AccountsAsync(ct);
        foreach (var account in accounts)
        {
            using var item = scopes.CreateScope();
            item.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(account.OrgId);
            try
            {
                var found = await item.ServiceProvider.GetRequiredService<AlloggiatiAccountReceipts>().DownloadAsync(account, ct);
                if (found > 0)
                    logger.LogInformation("{Receipts} Alloggiati receipts archived for account {AccountKey} of org {OrgId}", found, account.AccountKey, account.OrgId);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Alloggiati receipts of account {AccountKey} of org {OrgId} unavailable ({ErrorType})", account.AccountKey, account.OrgId, error.GetType().Name);
            }
        }
    }
}
