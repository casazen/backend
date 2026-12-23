using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Billing.Services;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Fiscal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Billing.External;
using Microsoft.Extensions.Configuration;
using Stripe.Checkout;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;
using StripeCustomerService = Stripe.CustomerService;

namespace Casazen.Infrastructure.Services;

/// <summary>Reads the applied items after Stripe has committed a subscription change.</summary>
public interface IStripeSubscriptionSnapshotReader
{
    Task<Stripe.Subscription> GetSubscriptionAsync(string subscriptionId, CancellationToken ct = default);
}

public class StripeBillingService(IConfiguration configuration) : IStripeBillingService, IStripeSubscriptionSnapshotReader
{
    public async Task<long> CollectedInvoiceAmountAsync(string invoiceId, CancellationToken ct = default)
    {
        // A paid invoice can also be settled out of band or with credits.
        long collected = 0;
        await foreach (var payment in new Stripe.InvoicePaymentService(CreateClient()).ListAutoPagingAsync(
            new Stripe.InvoicePaymentListOptions { Invoice = invoiceId, Status = "paid", Limit = 100 }, cancellationToken: ct))
        {
            if (payment.Payment?.PaymentIntentId is not null || payment.Payment?.ChargeId is not null)
                collected += payment.AmountPaid ?? 0;
        }
        return collected;
    }

    private const string SubscriptionMode = "subscription";
    private const string PlanTierMetadataKey = "planTier";
    internal const string QuoteKey = "commercialQuote";

    public Task<Stripe.Subscription> GetSubscriptionAsync(string subscriptionId, CancellationToken ct = default) =>
        ReadSubscriptionAsync(CreateClient(), subscriptionId, null, ct);

    internal static async Task<Stripe.Subscription> ReadSubscriptionAsync(Stripe.IStripeClient client, string subscriptionId,
        Stripe.SubscriptionGetOptions? options, CancellationToken ct)
    {
        var subscription = await new Stripe.SubscriptionService(client).GetAsync(subscriptionId, options, cancellationToken: ct);
        if (subscription.Items.HasMore)
        {
            var items = new List<Stripe.SubscriptionItem>();
            await foreach (var item in new Stripe.SubscriptionItemService(client).ListAutoPagingAsync(
                new Stripe.SubscriptionItemListOptions { Subscription = subscription.Id, Limit = 100 }, cancellationToken: ct))
                items.Add(item);

            subscription.Items.Data = items;
            subscription.Items.HasMore = false;
        }
        return subscription;
    }

    public async Task ReportAgencyUnitsAsync(string customerId, string eventName, int units, DateTime timestamp, CancellationToken ct)
    {
        await new Stripe.Billing.MeterEventService(CreateClient()).CreateAsync(new()
        {
            EventName = eventName,
            Timestamp = timestamp,
            Payload = new Dictionary<string, string>
            {
                ["stripe_customer_id"] = customerId,
                ["value"] = units.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
        }, cancellationToken: ct);
    }

    public const string AiCreditTopUpMetadataKey = "aiCreditTopUp";
    public const string AiCreditTopUpTokensMetadataKey = "aiCreditTokens";

    public async Task SetSubscriptionMetadataAsync(string subscriptionId, IReadOnlyDictionary<string, string> metadata, CancellationToken ct) =>
        await new Stripe.SubscriptionService(CreateClient()).UpdateAsync(
            subscriptionId,
            new Stripe.SubscriptionUpdateOptions { Metadata = new Dictionary<string, string>(metadata) },
            cancellationToken: ct);

    public async Task SetSubscriptionItemQuantityAsync(string subscriptionId, string priceId, long quantity, CancellationToken ct)
    {
        var items = new Stripe.SubscriptionItemService(CreateClient());
        var list = await items.ListAsync(new Stripe.SubscriptionItemListOptions { Subscription = subscriptionId, Limit = 100 }, cancellationToken: ct);
        var item = list.Data.FirstOrDefault(i => i.Price?.Id == priceId);
        if (quantity <= 0)
        {
            if (item is not null)
                await items.DeleteAsync(item.Id, new Stripe.SubscriptionItemDeleteOptions { ProrationBehavior = "create_prorations" }, cancellationToken: ct);
            return;
        }
        if (item is null)
        {
            await items.CreateAsync(new Stripe.SubscriptionItemCreateOptions
            {
                Subscription = subscriptionId,
                Price = priceId,
                Quantity = quantity,
                ProrationBehavior = "create_prorations",
            }, cancellationToken: ct);
            return;
        }
        if (item.Quantity == quantity) return;
        await items.UpdateAsync(item.Id, new Stripe.SubscriptionItemUpdateOptions { Quantity = quantity, ProrationBehavior = "create_prorations" }, cancellationToken: ct);
    }

    internal static bool IsSupplierAiTopUp(Stripe.Price price, long tokens) =>
        tokens == OrgAiCreditService.DefaultTopUpTokens &&
        price is
        {
            Active: true, Currency: "eur", TaxBehavior: "exclusive", Type: "one_time", UnitAmount: 300, BillingScheme: "per_unit",
            CustomUnitAmount: null, TransformQuantity: null
        } && price.UnitAmountDecimal is null or 300m;

    public async Task<string> CreateAiCreditTopUpCheckoutAsync(Org org, string priceId, long tokens, string successUrl, string cancelUrl, CancellationToken ct)
    {
        if (AgencyPilot.Selected(configuration, org.Id))
            throw new DomainRuleException("ai_credit_topup_unavailable", "AiCreditTopUpUnavailable");
        var client = CreateClient();
        if (org.OrgType == Casazen.Core.Entities.Enums.OrgType.Supplier)
        {
            var price = await new Stripe.PriceService(client).GetAsync(priceId, cancellationToken: ct);
            if (!IsSupplierAiTopUp(price, tokens))
                throw new InvalidOperationException("Invalid supplier AI credit price.");
        }
        else if (org.CommercialCatalog >= CommercialCatalogs.Base31 || priceId == OrgAiCreditService.BaseTopUpPrice(configuration))
        {
            if (tokens != OrgAiCreditService.DefaultTopUpTokens || string.IsNullOrWhiteSpace(org.StripeCustomerId) ||
                OrgAiCreditService.BaseTopUpPrice(configuration) != priceId)
                throw new DomainRuleException("ai_credit_topup_unavailable", "AiCreditTopUpUnavailable");
            Stripe.Price price;
            try
            {
                price = await new Stripe.PriceService(client).GetAsync(priceId, cancellationToken: ct);
            }
            catch (Stripe.StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new DomainRuleException("ai_credit_topup_unavailable", "AiCreditTopUpUnavailable");
            }
            if (price.Id != priceId || !ValidBaseAiTopUpPrice(price))
                throw new DomainRuleException("ai_credit_topup_unavailable", "AiCreditTopUpUnavailable");
        }
        var metadata = new Dictionary<string, string>
        {
            ["orgId"] = org.Id.ToString(),
            [AiCreditTopUpMetadataKey] = org.Id.ToString(),
            [AiCreditTopUpTokensMetadataKey] = tokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        var session = await new SessionService(client).CreateAsync(new SessionCreateOptions
        {
            Customer = org.StripeCustomerId,
            Mode = "payment",
            LineItems = [new SessionLineItemOptions { Price = priceId, Quantity = 1 }],
            SuccessUrl = successUrl,
            CancelUrl = cancelUrl,
            Metadata = metadata,
            PaymentIntentData = new SessionPaymentIntentDataOptions { Metadata = metadata },
            AutomaticTax = new SessionAutomaticTaxOptions { Enabled = true },
            InvoiceCreation = PlatformChargeInvoice(PlatformInvoiceOrigins.AiCredit, org.Id),
            CustomerUpdate = string.IsNullOrWhiteSpace(org.StripeCustomerId) ? null : new SessionCustomerUpdateOptions { Address = "auto", Name = "auto" },
        }, cancellationToken: ct);
        return session.Url ?? throw new InvalidOperationException("Stripe checkout session URL missing");
    }

    // Checkout copies no session metadata to the invoice it creates: the origin and the org travel on the invoice itself.
    internal static SessionInvoiceCreationOptions PlatformChargeInvoice(string origin, Guid orgId) => new()
    {
        Enabled = true,
        InvoiceData = new SessionInvoiceCreationInvoiceDataOptions { Metadata = PlatformInvoiceOrigins.Tag(origin, orgId) },
    };

    internal static bool ValidBaseAiTopUpPrice(Stripe.Price price) => Base31Offer.ValidTopUpPrice(price, "ai-topup");

    public async Task<string> EnsureCustomerAsync(Org org, CancellationToken cancellationToken = default)
    {

        if (!string.IsNullOrWhiteSpace(org.StripeCustomerId))
            return org.StripeCustomerId;

        var email = string.IsNullOrWhiteSpace(org.ContactEmail) ? null : org.ContactEmail;
        var service = new StripeCustomerService(CreateClient());
        var customer = await service.CreateAsync(new Stripe.CustomerCreateOptions
        {
            Email = email,
            Metadata = new Dictionary<string, string> { ["orgId"] = org.Id.ToString() },
        }, new Stripe.RequestOptions
        {
            // A retry after a failed save of the customer id gets the same customer back instead of a second one
            // (Stripe keeps idempotency keys for 24 hours). The e-mail is part of the key because Stripe refuses a
            // key reused with different parameters.
            IdempotencyKey = $"casazen-org-customer-{org.Id:N}-{ShortHash(email ?? string.Empty)}",
        }, cancellationToken);

        return customer.Id;
    }

    public Task<StripeCheckoutSession> CreateCheckoutSessionAsync(Org org, PlanTier planTier, string successUrl, string cancelUrl, CancellationToken cancellationToken = default) =>
        CreateCheckoutCoreAsync(org, planTier, successUrl, cancelUrl, cancellationToken, null);

    public Task<StripeCheckoutSession> CreateCommercialCheckoutSessionAsync(Org org, PlanTier planTier, string successUrl, string cancelUrl, CommercialSignup selection, CancellationToken cancellationToken = default) =>
        CreateCheckoutCoreAsync(org, planTier, successUrl, cancelUrl, cancellationToken, selection);

    private async Task<StripeCheckoutSession> CreateCheckoutCoreAsync(Org org, PlanTier planTier, string successUrl, string cancelUrl, CancellationToken cancellationToken, CommercialSignup? selection)
    {
        var options = Quote(configuration, org, planTier, successUrl, cancelUrl, selection);
        if (org.CommercialCatalog == CommercialCatalogs.Base31)
        {
            foreach (var line in Base31StripePricing.Lines(selection!))
                await Base31StripePricing.ValidateAsync(CreateClient(), configuration, line.Code, cancellationToken);
            if (!options.Metadata.ContainsKey(AgencyPilot.Marker) && selection!.PartnerCode is { } code)
            {
                var partner = await StripeDesignPartnerCodes.FindAsync(CreateClient(), code, cancellationToken)
                    ?? throw new DomainRuleException(DesignPartner.InvalidCode, "DesignPartnerCodeInvalid");
                options.Discounts = [new SessionDiscountOptions { PromotionCode = partner.PromotionCodeId }];
            }
        }
        else if (selection?.Profile == "agency")
        {
            foreach (var code in selection.Addons.Except(AgencyUsagePricing.IncludedFor(org.CommercialCatalog)).Prepend(AgencyUsagePricing.Base))
                await AgencyUsagePricing.ValidateAsync(CreateClient(), configuration, code, cancellationToken);
        }
        var service = new SessionService(CreateClient());
        var session = await service.CreateAsync(
            options,
            cancellationToken: cancellationToken);

        if (options.Metadata.ContainsKey(AgencyPilot.Marker) && session.AmountTotal != 0)
        {
            await service.ExpireAsync(session.Id, cancellationToken: cancellationToken);
            throw AgencyUsagePricing.Unavailable();
        }

        return new StripeCheckoutSession(
            session.Id,
            session.Url ?? throw new InvalidOperationException("Stripe checkout session URL missing"),
            planTier);
    }

    internal static SessionCreateOptions Quote(IConfiguration config, Org org, PlanTier tier, string successUrl, string cancelUrl, CommercialSignup? selection)
    {
        if (selection?.Addons.Any(code => CommercialPricing.SeparateFiscalModule(config, code) &&
            !CommercialPricing.IsIncluded(tier, code, org.CommercialCatalog)) == true)
            throw new DomainRuleException("commercial_addon_unavailable", BillingPrices.PlanUnavailableMessageKey);
        var base31 = org.CommercialCatalog == CommercialCatalogs.Base31;
        if (base31 && (selection is null || selection.PlanTier != tier.ToString() || !Base31Offer.CanSell(config, selection)))
            throw AgencyUsagePricing.Unavailable();

        var pilot = AgencyPilot.Selected(config, org.Id);
        if (pilot && (!base31 || tier != PlanTier.Agency || selection?.Profile != "agency"))
            throw AgencyUsagePricing.Unavailable();

        var metered = !base31 && selection?.Profile == "agency";
        var priceId = (base31 ? Base31StripePricing.PriceId(config, tier == PlanTier.Agency ? Base31StripePricing.Agency : Base31StripePricing.Host)
            : metered ? AgencyUsagePricing.PriceId(config, AgencyUsagePricing.Base) : BillingPrices.Resolve(config, tier))
            ?? throw AgencyUsagePricing.Unavailable();
        var metadata = new Dictionary<string, string>
        {
            ["orgId"] = org.Id.ToString(),
            [PlanTierMetadataKey] = tier.ToString(),
            ["basePriceId"] = priceId,
        };
        var options = BuildCommercialCheckoutOptions(org.StripeCustomerId, priceId, successUrl, cancelUrl, metadata, selection,
            code => base31 ? Base31StripePricing.PriceId(config, code) :
                metered ? AgencyUsagePricing.PriceId(config, code) : CommercialPricing.Price(config, code, tier),
            code => metered ? null : CommercialPricing.PerPropertyPrice(config, code, tier), org.CommercialCatalog);
        if (selection is not null)
        {
            if (pilot)
            {
                options.PaymentMethodCollection = "if_required";
                options.Discounts = [new SessionDiscountOptions { Coupon = AgencyPilot.CouponId }];
                metadata[AgencyPilot.Marker] = AgencyPilot.CouponId;
            }
            metadata["commercialConfiguration"] = selection.Fingerprint;
            // A price change must expire the open session without invalidating the signature of a paid contract.
            var lines = options.LineItems.Select(item => new { item.Price, item.Quantity });
            var quote = System.Text.Json.JsonSerializer.Serialize(new { org.Id, org.CommercialCatalog, selection.Fingerprint, lines, cancelUrl });
            if (pilot) quote += AgencyPilot.CouponId;
            metadata[QuoteKey] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(quote)));
        }
        return options;
    }

    public static SessionCreateOptions BuildCommercialCheckoutOptions(string? customerId, string priceId,
        string successUrl, string cancelUrl, Dictionary<string, string> metadata, CommercialSignup? selection,
        Func<string, string?> addonPrice, Func<string, string?>? perPropertyPrice = null, int catalog = CommercialCatalogs.Current)
    {
        if (selection?.Validate(catalog) is not null) throw new ArgumentException("Invalid commercial selection", nameof(selection));
        var options = BuildCheckoutSessionOptions(customerId, priceId, successUrl, cancelUrl, metadata);
        if (catalog == CommercialCatalogs.Base31)
        {
            if (selection is null) throw AgencyUsagePricing.Unavailable();
            metadata[Base31StripePricing.CatalogKey] = Base31StripePricing.Version;
            if (selection.PartnerCode is { } partnerCode) metadata[DesignPartner.CodeKey] = partnerCode;
            options.LineItems = Base31StripePricing.Lines(selection).Select(line => new SessionLineItemOptions
            {
                Price = line.Code is Base31StripePricing.Host or Base31StripePricing.Agency ? priceId :
                    addonPrice(line.Code) ?? throw AgencyUsagePricing.Unavailable(),
                Quantity = line.Quantity,
            }).ToList();
            return options;
        }
        var agency = selection?.Profile == "agency";
        if (agency)
        {
            metadata[AgencyUsagePricing.MetadataKey] = AgencyUsagePricing.Version;
            options.PaymentMethodCollection = "always";
            options.SubscriptionData.BillingMode = new() { Type = "flexible" };
            var now = DateTime.UtcNow;
            options.SubscriptionData.BillingCycleAnchor = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
            options.LineItems[0].Quantity = null;
        }
        PlanCatalog.TryParseTier(selection?.PlanTier, out var selectedTier);
        foreach (var code in selection?.Addons ?? [])
        {
            if (CommercialPricing.IsIncluded(selectedTier, code, catalog)) continue;
            var price = addonPrice(code)
                ?? throw new DomainRuleException("commercial_addon_unavailable", BillingPrices.PlanUnavailableMessageKey);
            options.LineItems.Add(new SessionLineItemOptions { Price = price, Quantity = agency ? null : 1 });
            // The per-property part starts at one property; the daily usage job keeps it at the number of properties of the org.
            if (!agency && perPropertyPrice?.Invoke(code) is { } perProperty)
                options.LineItems.Add(new SessionLineItemOptions { Price = perProperty, Quantity = 1 });
        }
        return options;
    }

    /// <summary>
    /// Checkout Session of a plan with Stripe Tax (PL-13, A1-08). CasaZen applies no rate of its own: Stripe Tax computes
    /// the VAT from the customer's billing address and tax id and from the tax registrations of the Stripe account
    /// (Italian VAT, OSS, reverse charge for a non-domestic EU VAT id; Italian tax rules). Parameters (Stripe API
    /// reference in the Stripe.net 50.1.0 docs, API 2025-12-15.clover):
    /// <list type="bullet">
    ///   <item><c>automatic_tax[enabled]</c>: tax computed for the session and for the resulting subscription and
    ///   invoices, renewals included;</item>
    ///   <item><c>billing_address_collection=required</c>: the full billing address is always asked;</item>
    ///   <item><c>tax_id_collection[enabled]</c>: the customer can enter a VAT id, saved on the Stripe customer and
    ///   verified by Stripe (VIES);</item>
    ///   <item><c>customer_update[address|name]=auto</c>: the address and the (business) name collected are saved on
    ///   the existing customer, otherwise Stripe Tax would not use them for the renewals.</item>
    /// </list>
    /// </summary>
    public static SessionCreateOptions BuildCheckoutSessionOptions(
        string? customerId,
        string priceId,
        string successUrl,
        string cancelUrl,
        Dictionary<string, string> metadata) => new()
        {
            Customer = customerId,
            Mode = SubscriptionMode,
            LineItems = [new SessionLineItemOptions { Price = priceId, Quantity = 1 }],
            SuccessUrl = successUrl,
            CancelUrl = cancelUrl,
            Metadata = metadata,
            SubscriptionData = new SessionSubscriptionDataOptions { Metadata = metadata },
            AutomaticTax = new SessionAutomaticTaxOptions { Enabled = true },
            BillingAddressCollection = "required",
            TaxIdCollection = new SessionTaxIdCollectionOptions { Enabled = true },
            CustomerUpdate = string.IsNullOrWhiteSpace(customerId)
            ? null
            : new SessionCustomerUpdateOptions { Address = "auto", Name = "auto" },
        };

    public async Task<IReadOnlyList<StripeCheckoutSession>> ListOpenCheckoutSessionsAsync(
        string customerId,
        CancellationToken cancellationToken = default)
    {

        var service = new SessionService(CreateClient());
        var sessions = new List<StripeCheckoutSession>();
        await foreach (var session in service.ListAutoPagingAsync(
                           new SessionListOptions { Customer = customerId, Status = "open", Limit = 100 },
                           cancellationToken: cancellationToken))
        {
            if (session.Metadata?.ContainsKey(WorkspaceSdiBillingService.OrderKey) == true ||
                !string.Equals(session.Mode, SubscriptionMode, StringComparison.Ordinal) || string.IsNullOrEmpty(session.Url))
                continue;

            PlanTier? tier = session.Metadata is not null &&
                             session.Metadata.TryGetValue(PlanTierMetadataKey, out var raw) &&
                             PlanCatalog.TryParseTier(raw, out var parsed)
                ? parsed
                : null;
            var metered = session.Metadata?.GetValueOrDefault(AgencyUsagePricing.MetadataKey) == AgencyUsagePricing.Version;
            var base31 = session.Metadata?.GetValueOrDefault(Base31StripePricing.CatalogKey) == Base31StripePricing.Version;
            if (!base31 && tier is { } quotedTier &&
                session.Metadata?.GetValueOrDefault("basePriceId") != (metered
                    ? AgencyUsagePricing.PriceId(configuration, AgencyUsagePricing.Base)
                    : BillingPrices.Resolve(configuration, quotedTier)))
                tier = null;
            sessions.Add(new StripeCheckoutSession(session.Id, session.Url, tier,
                session.Metadata?.GetValueOrDefault(QuoteKey) ?? session.Metadata?.GetValueOrDefault("commercialConfiguration"),
                session.SuccessUrl, session.Metadata?.GetValueOrDefault(AgencyUsagePricing.MetadataKey)));
        }

        return sessions;
    }

    public async Task ExpireCheckoutSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await new SessionService(CreateClient()).ExpireAsync(sessionId, cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlyList<StripeSubscriptionSummary>> ListSubscriptionsAsync(
        string customerId,
        CancellationToken cancellationToken = default)
    {

        var service = new Stripe.SubscriptionService(CreateClient());
        var subscriptions = new List<StripeSubscriptionSummary>();
        await foreach (var subscription in service.ListAutoPagingAsync(
                           new Stripe.SubscriptionListOptions { Customer = customerId, Status = "all", Limit = 100 },
                           cancellationToken: cancellationToken))
        {
            if (subscription.Metadata?.ContainsKey(WorkspaceSdiBillingService.OrderKey) == true) continue;
            subscriptions.Add(new StripeSubscriptionSummary(subscription.Id, subscription.Status));
        }

        return subscriptions;
    }

    public async Task<string> CreatePortalSessionAsync(
        Org org,
        string returnUrl,
        CancellationToken cancellationToken = default)
    {

        if (string.IsNullOrWhiteSpace(org.StripeCustomerId))
            throw new InvalidOperationException("Org has no Stripe customer id");

        ArgumentException.ThrowIfNullOrWhiteSpace(returnUrl);

        var service = new Stripe.BillingPortal.SessionService(CreateClient());
        var session = await service.CreateAsync(new Stripe.BillingPortal.SessionCreateOptions
        {
            Customer = org.StripeCustomerId,
            ReturnUrl = returnUrl,
        }, cancellationToken: cancellationToken);

        return session.Url ?? throw new InvalidOperationException("Stripe portal session URL missing");
    }

    public async Task<IReadOnlyList<StripeTaxRateSummary>> GetTaxRatesAsync(
        IReadOnlyCollection<string> taxRateIds,
        CancellationToken cancellationToken = default)
    {

        var service = new Stripe.TaxRateService(CreateClient());
        var rates = new List<StripeTaxRateSummary>();
        foreach (var id in taxRateIds.Distinct(StringComparer.Ordinal))
        {
            var rate = await service.GetAsync(id, cancellationToken: cancellationToken);
            rates.Add(new StripeTaxRateSummary(rate.Id, rate.Country, rate.EffectivePercentage, rate.Jurisdiction));
        }

        return rates;
    }

    public async Task<IReadOnlyList<StripeCustomerTaxId>> ListCustomerTaxIdsAsync(
        string customerId,
        CancellationToken cancellationToken = default)
    {

        var service = new Stripe.CustomerTaxIdService(CreateClient());
        var taxIds = new List<StripeCustomerTaxId>();
        await foreach (var taxId in service.ListAutoPagingAsync(
                           customerId,
                           new Stripe.CustomerTaxIdListOptions { Limit = 100 },
                           cancellationToken: cancellationToken))
        {
            taxIds.Add(new StripeCustomerTaxId(taxId.Type, taxId.Value, taxId.Verification?.Status));
        }

        return taxIds;
    }

    public PlanTier? MapPriceIdToTier(string? priceId) => BillingPrices.TierOf(configuration, priceId);

    private static string ShortHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    private Stripe.StripeClient CreateClient() => new(configuration["Stripe:SecretKey"]);
}
