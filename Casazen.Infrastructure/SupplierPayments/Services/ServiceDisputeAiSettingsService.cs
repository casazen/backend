using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.SupplierPayments;
using Casazen.Core.SupplierPayments.Contracts;
using Casazen.Core.SupplierPayments.Entities;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.SupplierPayments.Services;

public sealed class ServiceDisputeAiSettingsService(
    AppDbContext db,
    ILogger<ServiceDisputeAiSettingsService> logger,
    IAiRuntimeSettings? aiRuntime = null,
    TimeProvider? clock = null) : IServiceDisputeAiSettingsService
{
    public async Task<ServiceDisputeAiPolicy> GetPolicyAsync(CancellationToken cancellationToken = default)
    {
        var row = await db.ServiceDisputeAiSettings.AsNoTracking().OrderBy(s => s.UpdatedAt).FirstOrDefaultAsync(cancellationToken);
        return row is null ? ServiceDisputeAiPolicy.Default : new ServiceDisputeAiPolicy(row.AutoDecide, row.ConfidenceThresholdPercent, row.MaxAutoRefundCents);
    }

    public async Task<ServiceDisputeAiSettingsView> GetAsync(CancellationToken cancellationToken = default)
    {
        var row = await db.ServiceDisputeAiSettings.AsNoTracking().OrderBy(s => s.UpdatedAt).FirstOrDefaultAsync(cancellationToken);
        var policy = row is null ? ServiceDisputeAiPolicy.Default : new ServiceDisputeAiPolicy(row.AutoDecide, row.ConfidenceThresholdPercent, row.MaxAutoRefundCents);
        return new ServiceDisputeAiSettingsView(policy, await ProviderConfiguredAsync(cancellationToken), row?.UpdatedAt, row?.UpdatedBy);
    }

    public async Task<ServiceDisputeAiSettingsView> UpdateAsync(
        ServiceDisputeAiPolicy policy,
        string actorUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorUserId);
        if (!ServiceDisputeAiRules.ValidPolicy(policy.ThresholdPercent, policy.MaxAutoRefundCents))
            throw ServiceDisputeErrors.AiSettingsNotValid();

        var row = await db.ServiceDisputeAiSettings.OrderBy(s => s.UpdatedAt).FirstOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            row = new ServiceDisputeAiSettings();
            db.ServiceDisputeAiSettings.Add(row);
        }

        row.AutoDecide = policy.AutoDecide;
        row.ConfidenceThresholdPercent = policy.ThresholdPercent;
        row.MaxAutoRefundCents = policy.MaxAutoRefundCents;
        row.UpdatedAt = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        row.UpdatedBy = actorUserId.Length > 255 ? actorUserId[..255] : actorUserId;
        await db.SaveChangesAsync(cancellationToken);

        logger.LogWarning(
            "Dispute AI settings changed by {ActorUserId}: automatic {AutoDecide}, threshold {Threshold}%, max refund {MaxRefundCents} cents",
            actorUserId, policy.AutoDecide, policy.ThresholdPercent, policy.MaxAutoRefundCents);
        return await GetAsync(cancellationToken);
    }

    private async Task<bool> ProviderConfiguredAsync(CancellationToken cancellationToken)
    {
        if (aiRuntime is null)
            return false;

        var options = await aiRuntime.GetEffectiveAsync(cancellationToken);
        return !string.Equals(options.Provider, AiOptions.StubProvider, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(options.ApiKey);
    }
}
