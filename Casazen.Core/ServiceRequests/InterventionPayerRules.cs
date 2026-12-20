using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests.Enums;
using Casazen.Core.Suppliers;

namespace Casazen.Core.ServiceRequests;

public static class InterventionPayerRules
{
    // Once the work is completed its cost is final and may already sit on a settlement or a payment: the payer no longer moves.
    public static bool CanChange(ServiceRequestStatus status) => ServiceRequestStateMachine.IsOpenJob(status);

    public static string? RefusalOf(ServiceRequestPayer payer, bool hasBooking, bool propertyHasOwner) => payer switch
    {
        ServiceRequestPayer.Agency => null,
        ServiceRequestPayer.Guest => hasBooking ? null : ServiceRequestInterventionErrors.PayerGuestNeedsBooking,
        ServiceRequestPayer.Owner => propertyHasOwner ? null : ServiceRequestInterventionErrors.PayerOwnerMissing,
        _ => ServiceRequestInterventionErrors.PayerInvalid,
    };
}

public static class ServiceRequestReassignRules
{
    // Only a request nobody answered yet changes hands: once taken, the supplier has committed its agenda and possibly a prepayment.
    // A request with backups is a group the CasaZen job resolves on its own, so it is never reassigned by hand.
    public static string? RefusalOf(ServiceRequestStatus status, Guid? groupId, Guid currentSupplierOrgId, Guid newSupplierOrgId)
    {
        if (status != ServiceRequestStatus.Richiesto || groupId is not null)
            return ServiceRequestInterventionErrors.ReassignNotAllowed;

        return currentSupplierOrgId == newSupplierOrgId ? ServiceRequestInterventionErrors.ReassignSameSupplier : null;
    }
}

public static class ServiceRequestInterventionErrors
{
    public const string PayerInvalid = "service_request_payer_invalid";

    public const string PayerGuestNeedsBooking = "service_request_payer_guest_needs_booking";

    public const string PayerOwnerMissing = "service_request_payer_owner_missing";

    public const string PayerLocked = "service_request_payer_locked";

    public const string ReassignNotAllowed = "service_request_reassign_not_allowed";

    public const string ReassignSameSupplier = "service_request_reassign_same_supplier";

    public static string MessageKeyOf(string code) => code switch
    {
        PayerInvalid => "ServiceRequestPayerInvalid",
        PayerGuestNeedsBooking => "ServiceRequestPayerGuestNeedsBooking",
        PayerOwnerMissing => "ServiceRequestPayerOwnerMissing",
        PayerLocked => "ServiceRequestPayerLocked",
        ReassignNotAllowed => "ServiceRequestReassignNotAllowed",
        ReassignSameSupplier => "ServiceRequestReassignSameSupplier",
        _ => throw new ArgumentOutOfRangeException(nameof(code), code, "Not an intervention error code."),
    };

    public static IReadOnlyList<string> Codes { get; } =
        [PayerInvalid, PayerGuestNeedsBooking, PayerOwnerMissing, PayerLocked, ReassignNotAllowed, ReassignSameSupplier];
}
