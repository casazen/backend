using Casazen.Core.Entities;
using Casazen.Core.Services;
using Microsoft.Extensions.Configuration;
using Stripe;

namespace Casazen.Infrastructure.Services;

internal static class AgencyPilot
{
    internal const string CouponId = "casazen-agency-pilot-zero-01";
    internal const string Marker = "agencyPilot";
    internal const string Preview = "pilot_preview";

    internal static bool Selected(IConfiguration configuration, Guid orgId) =>
        orgId != Guid.Empty && configuration.GetValue<Guid?>("Billing:Base31:Pilot:OrgId") == orgId;

    internal static bool IsPreview(Invoice invoice)
    {
        var details = invoice.Parent?.SubscriptionDetails;
        return details?.Metadata?.GetValueOrDefault(Marker) == CouponId &&
            !string.IsNullOrWhiteSpace(details.SubscriptionId) &&
            !string.IsNullOrWhiteSpace(invoice.CustomerId) &&
            Guid.TryParse(details.Metadata.GetValueOrDefault("orgId"), out var id) && id != Guid.Empty &&
            invoice is { Status: "paid", Currency: "eur", Subtotal: > 0, Total: 0, AmountDue: 0, AmountPaid: 0, AmountRemaining: 0 } &&
            invoice.TotalDiscountAmounts?.Sum(d => d.Amount) == invoice.Subtotal &&
            invoice.TotalExcludingTax is null or 0 && (invoice.TotalTaxes?.Sum(t => t.Amount) ?? 0) == 0;
    }

    internal static bool Matches(Invoice invoice, Org org) =>
        IsPreview(invoice) && org.CommercialCatalog == CommercialCatalogs.Base31 &&
        org.StripeCustomerId == invoice.CustomerId &&
        Guid.TryParse(invoice.Parent.SubscriptionDetails.Metadata["orgId"], out var id) && org.Id == id &&
        (string.IsNullOrEmpty(org.SubscriptionId) || org.SubscriptionId == invoice.Parent.SubscriptionDetails.SubscriptionId);
}
