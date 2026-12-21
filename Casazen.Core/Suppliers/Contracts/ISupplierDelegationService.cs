namespace Casazen.Core.Suppliers.Contracts;

public sealed record SupplierDelegationGrant(Guid AgencyOrgId, Guid SupplierOrgId, string ActorUserId);

public interface ISupplierDelegationService
{
    /// <summary>
    /// The grant of an admin of <paramref name="agencyOrgId"/> to work for <paramref name="supplierOrgId"/>, or <c>null</c> when the
    /// flag is off or the two have no active trusted relation with the delegated access on.
    /// </summary>
    Task<SupplierDelegationGrant?> FindGrantAsync(
        Guid agencyOrgId, Guid supplierOrgId, string actorUserId, CancellationToken cancellationToken = default);

    /// <summary>The ids among <paramref name="requestIds"/> that the agency of the grant sent to its supplier.</summary>
    Task<IReadOnlySet<Guid>> AgencyRequestIdsAsync(
        SupplierDelegationGrant grant, IReadOnlyCollection<Guid> requestIds, CancellationToken cancellationToken = default);
}
