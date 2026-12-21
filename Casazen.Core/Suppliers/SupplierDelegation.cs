using Casazen.Core.Services;

namespace Casazen.Core.Suppliers;

public static class SupplierDelegation
{
    public const string HeaderName = "X-Casazen-Delegated-Supplier";

    public const string DeniedCode = "supplier_delegation_denied";

    public const string UnavailableCode = "supplier_delegation_unavailable";

    public const string NotAgencyRequestCode = "supplier_delegation_not_agency_request";

    /// <summary>
    /// The answer of a batch taken for the supplier by an agency admin, in the order asked: the agency's requests as the batch answered
    /// them, every other one refused and left untouched.
    /// </summary>
    public static IReadOnlyList<ServiceRequestBatchResult> MergeAgencyOnly(
        IReadOnlyList<Guid> askedIds,
        IReadOnlySet<Guid> agencyIds,
        IReadOnlyList<ServiceRequestBatchResult> agencyResults)
    {
        var byId = agencyResults.GroupBy(result => result.Id).ToDictionary(group => group.Key, group => group.First());
        return askedIds
            .Select(id => agencyIds.Contains(id) && byId.TryGetValue(id, out var result)
                ? result
                : new ServiceRequestBatchResult(id, false, null, NotAgencyRequestCode, "SupplierDelegationNotAgencyRequest", []))
            .ToList();
    }

    public static bool TryParseHeader(string? value, out Guid supplierOrgId) =>
        Guid.TryParse(value?.Trim(), out supplierOrgId) && supplierOrgId != Guid.Empty;
}
