namespace Casazen.Core.SupplierPayments.Contracts;

public sealed record ServiceDisputeAiSettingsView(
    ServiceDisputeAiPolicy Policy,
    bool ProviderConfigured,
    DateTime? UpdatedAt,
    string? UpdatedBy);

public interface IServiceDisputeAiSettingsService
{
    Task<ServiceDisputeAiPolicy> GetPolicyAsync(CancellationToken cancellationToken = default);

    Task<ServiceDisputeAiSettingsView> GetAsync(CancellationToken cancellationToken = default);

    Task<ServiceDisputeAiSettingsView> UpdateAsync(ServiceDisputeAiPolicy policy, string actorUserId, CancellationToken cancellationToken = default);
}
