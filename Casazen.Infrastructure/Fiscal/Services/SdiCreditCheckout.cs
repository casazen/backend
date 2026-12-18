using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Fiscal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Stripe.Checkout;

namespace Casazen.Infrastructure.Services;

public static class SdiCreditCheckout
{
    private const string Code = "sdi-topup";

    public static bool Available(Org org, IConfiguration configuration) =>
        !CommercialPricing.SeparateSdi(configuration) && org.CommercialCatalog == CommercialCatalogs.Base31 &&
        org.SubscriptionStatus is SubscriptionStatus.Active or SubscriptionStatus.Trialing &&
        CommercialModuleAccess.Allows(org, CommercialAddon.Sdi, configuration) &&
        !string.IsNullOrWhiteSpace(org.StripeCustomerId) &&
        Base31Offer.TopUpPrice(configuration, Code) is not null;

    public static async Task<string?> CreateAsync(AppDbContext db, IConfiguration configuration, Org org, string vatNumber,
        string successUrl, string cancelUrl, CancellationToken ct, Stripe.IStripeClient? client = null)
    {
        if (!Available(org, configuration) || SdiDocumentQuota.VatOf(vatNumber) is not { } vat)
            return null;
        var quotas = await SdiDocumentQuota.MonthAsync(db, configuration, org, SdiSendUsage.PeriodOf(DateTime.UtcNow), ct);
        if (!quotas.Any(q => q.VatNumber == vat))
            return null;

        client ??= new Stripe.StripeClient(configuration["Stripe:SecretKey"]);
        var priceId = Base31Offer.TopUpPrice(configuration, Code)!;
        Stripe.Price price;
        try
        {
            price = await new Stripe.PriceService(client).GetAsync(priceId, cancellationToken: ct);
        }
        catch (Stripe.StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        if (price.Id != priceId || !Base31Offer.ValidTopUpPrice(price, Code))
            return null;

        var session = await new SessionService(client).CreateAsync(new SessionCreateOptions
        {
            Customer = org.StripeCustomerId,
            Mode = "payment",
            LineItems = [new SessionLineItemOptions { Price = priceId, Quantity = 1 }],
            SuccessUrl = successUrl,
            CancelUrl = cancelUrl,
            Metadata = new Dictionary<string, string>
            {
                ["orgId"] = org.Id.ToString(),
                [SdiDocumentQuota.TopUpKey] = org.Id.ToString(),
                [SdiDocumentQuota.VatKeyMetadata] = SdiDocumentQuota.Key(configuration, org.Id, vat),
            },
            AutomaticTax = new SessionAutomaticTaxOptions { Enabled = true },
            InvoiceCreation = StripeBillingService.PlatformChargeInvoice(PlatformInvoiceOrigins.SdiCredit, org.Id),
            CustomerUpdate = new SessionCustomerUpdateOptions { Address = "auto", Name = "auto" },
        }, cancellationToken: ct);
        return session.Url;
    }
}
