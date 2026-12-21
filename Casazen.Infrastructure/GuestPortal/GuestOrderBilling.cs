using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;

namespace Casazen.Infrastructure.GuestPortal;

public static class GuestOrderBilling
{
    public static bool Attach(GuestSupplierOrder order, string? name, string? email, PrivateCustomerBillingInput? input)
    {
        if (!order.StripeLive && input is null) return true;
        var recipient = PrivateCustomerBilling.ForCorrection(input, name, email);
        if (recipient == null) return false;
        order.CustomerBillingJson = JsonSerializer.Serialize(recipient);
        order.BillingNextAttemptAt = order.CreatedAt;
        return true;
    }

    // The guest order remains the only source of payment and refund data. This adapter is never attached to EF.
    public static ServiceRequestPayment ForInvoice(GuestSupplierOrder order, Org seller)
    {
        if (order.SupplierOrgId != seller.Id || order.CustomerBillingJson is null ||
            !(order.StripeLive ^ order.StripeSandbox) || string.IsNullOrWhiteSpace(order.StripePaymentIntentId))
            throw new InvalidOperationException("Invalid guest invoice source.");

        return new ServiceRequestPayment
        {
            Id = order.Id,
            ServiceRequestId = order.Id,
            SupplierOrgId = seller.Id,
            SupplierOrg = seller,
            AmountCents = checked(order.SupplierPriceCents + order.CommissionCents),
            Currency = order.Currency,
            PayerKind = ServicePayerKind.Private,
            FundsModel = ServiceFundsModel.PlatformHeld,
            BillingJson = order.BillingJson,
            ReleasedAt = order.StripeReleasedAt,
            RefundedCents = order.RefundCents,
            ServiceRequest = new ServiceRequest
            {
                Id = order.Id,
                OrgId = seller.Id,
                SupplierOrgId = seller.Id,
                RentalContext = ServiceRequestRentalContext.Showcase,
                ServiceNameSnapshot = order.ServiceName,
                CustomerBillingJson = order.CustomerBillingJson,
            }
        };
    }
}
