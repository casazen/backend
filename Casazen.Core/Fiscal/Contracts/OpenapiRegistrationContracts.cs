using Casazen.Core.Entities;
using Casazen.Core.Leases;

namespace Casazen.Core.Services;

public interface IOpenapiRegistrationCheckoutService
{
    Task<CheckoutResult> CreateCheckoutSessionAsync(
        Guid leaseId,
        Guid orgId,
        string userId,
        CancellationToken cancellationToken = default);
}

public interface IOpenapiRegistrationPaymentGate
{
    Task EnsurePaidAsync(LeaseContract lease, CancellationToken cancellationToken = default);
}

public interface IOpenapiRegistrationPreparation
{
    Task<OpenapiPreparationResult> GetAsync(Guid leaseId, CancellationToken ct = default);
    Task<OpenapiPreparationResult> SaveAsync(Guid leaseId, OpenapiRegistrationData data, CancellationToken ct = default);
    Task EnsureReadyAsync(LeaseContract lease, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string>> BuildSearchAsync(LeaseContract lease, ReadOnlyMemory<byte> signedContract, CancellationToken ct = default);
}
