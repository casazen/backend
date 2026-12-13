using Casazen.Core.Services;
using Hangfire;

namespace Casazen.Infrastructure.Jobs;

public sealed class AddonPurchaseRecoveryJob(IOrgAddonService purchases)
{
    [DisableConcurrentExecution(300)]
    public Task ExecuteAsync(CancellationToken ct) => purchases.RecoverPendingPurchasesAsync(ct);
}
