using Casazen.Core.Entities;
using Casazen.Core.ServiceRequests.Enums;

namespace Casazen.Core.ServiceRequests.Contracts;

// Implemented by ServiceRequestService: the request is loaded, judged and saved (xmin check, supplier calendar lock) by the same code as every
// other host action. The web layer has already checked the caller's scope and permission on the request's property.
public interface IServiceRequestInterventionActions
{
    Task<ServiceRequest> SetPayerAsync(Guid id, Guid hostOrgId, ServiceRequestPayer payer, CancellationToken cancellationToken = default);

    Task<ServiceRequest> ReassignAsync(
        Guid id, Guid hostOrgId, Guid newSupplierOrgId, string userId, CancellationToken cancellationToken = default);

    Task<ServiceRequest> RateSupplierAsync(Guid id, Guid hostOrgId, int rating, CancellationToken cancellationToken = default);
}
