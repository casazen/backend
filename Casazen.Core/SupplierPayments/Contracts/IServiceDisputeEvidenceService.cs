using Casazen.Core.Services;
using Casazen.Core.SupplierPayments.Enums;

namespace Casazen.Core.SupplierPayments.Contracts;

public interface IServiceDisputeEvidenceService
{
    Task<IReadOnlyList<ServiceDisputePhoto>> AddPhotoAsync(
        Guid serviceRequestId,
        ServiceDisputeParty party,
        Guid? partyOrgId,
        Stream content,
        CancellationToken cancellationToken = default);

    Task<ServiceRequestPhotoContent?> OpenPhotoAsync(
        Guid serviceRequestId,
        ServiceDisputeParty party,
        Guid? partyOrgId,
        Guid photoId,
        CancellationToken cancellationToken = default);

    /// <summary>A work photo for the payer: the caller already proved the payer owns the request.</summary>
    Task<ServiceRequestPhotoContent?> OpenWorkPhotoForPayerAsync(Guid serviceRequestId, Guid photoId, CancellationToken cancellationToken = default);

    Task<ServiceRequestPhotoContent?> OpenPhotoForAdminAsync(Guid disputeId, Guid photoId, CancellationToken cancellationToken = default);

    Task<ServiceRequestPhotoContent?> OpenWorkPhotoForAdminAsync(Guid disputeId, Guid photoId, CancellationToken cancellationToken = default);
}
