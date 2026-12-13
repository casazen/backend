using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Microsoft.Extensions.Configuration;
using Stripe.Checkout;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;
using StripeCustomerService = Stripe.CustomerService;


namespace Casazen.Infrastructure.Services;

public class StripeBillingService(IConfiguration configuration) : IStripeBillingService
{
    private readonly Stripe.IStripeClient? injectedClient;

    internal StripeBillingService(IConfiguration configuration, Stripe.IStripeClient stripeClient) : this(configuration) =>
        injectedClient = stripeClient;

    private const string SubscriptionMode = "subscription";
    private const string PlanTierMetadataKey = "planTier";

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

    private const string AddonPurchaseMetadataKey = "casazenAddonPurchase";

    public async Task<StripeAddonSnapshot> ReadAddonSubscriptionAsync(string subscriptionId, CancellationToken ct)
    {
        var subscription = await new Stripe.SubscriptionService(CreateClient()).GetAsync(subscriptionId, cancellationToken: ct);
        if (subscription.Items is null || subscription.Items.HasMore)
            throw new InvalidOperationException("Cannot safely snapshot all subscription items.");

        return new StripeAddonSnapshot(
            subscription.Metadata?.GetValueOrDefault("commercialConfiguration"),
            subscription.Metadata?.GetValueOrDefault(AddonPurchaseMetadataKey),
            subscription.Status, subscription.CustomerId,
            subscription.Items.Data.Select(i => new StripeAddonItem(i.Id, i.Price.Id, i.Quantity)).ToArray(),
            subscription.LatestInvoiceId, subscription.Items.Data.FirstOrDefault()?.CurrentPeriodEnd);
    }

    public async Task UpdateAddonSubscriptionAsync(string subscriptionId, StripeAddonSnapshot current,
        IReadOnlyDictionary<string, long> quantities, string? fingerprint, string? purchaseId,
        string idempotencyKey, DateTime prorationDate, CancellationToken ct)
    {
        var observed = await ReadAddonSubscriptionAsync(subscriptionId, ct);
        if (observed.Fingerprint != current.Fingerprint || observed.PurchaseId != current.PurchaseId ||
            observed.Status != current.Status || observed.CustomerId != current.CustomerId ||
            observed.LatestInvoiceId != current.LatestInvoiceId || observed.PeriodEnd != current.PeriodEnd ||
            !observed.Items.OrderBy(i => i.Id, StringComparer.Ordinal).SequenceEqual(current.Items.OrderBy(i => i.Id, StringComparer.Ordinal)))
            throw new InvalidOperationException("Stripe subscription changed before the add-on mutation.");

        List<Stripe.SubscriptionItemOptions> changes = [];
        foreach (var (priceId, quantity) in quantities.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var existing = current.Items.SingleOrDefault(i => i.PriceId == priceId);
            if (existing is null)
            {
                if (quantity > 0) changes.Add(new() { Price = priceId, Quantity = quantity });
            }
            else if (quantity == 0)
                changes.Add(new() { Id = existing.Id, Deleted = true });
            else if (existing.Quantity != quantity)
                changes.Add(new() { Id = existing.Id, Quantity = quantity });
        }

        try
        {
            await new Stripe.SubscriptionService(CreateClient()).UpdateAsync(subscriptionId,
                new Stripe.SubscriptionUpdateOptions
                {
                    Items = changes.Count == 0 ? null : changes,
                    Metadata = new Dictionary<string, string>
                    {
                        ["commercialConfiguration"] = fingerprint ?? string.Empty,
                        [AddonPurchaseMetadataKey] = purchaseId ?? string.Empty,
                    },
                    ProrationBehavior = "create_prorations",
                    ProrationDate = changes.Count == 0 ? null : prorationDate,
                    PaymentBehavior = "error_if_incomplete",
                },
                new Stripe.RequestOptions { IdempotencyKey = idempotencyKey }, ct);
        }
        catch (Stripe.StripeException ex) when ((int)ex.HttpStatusCode is 400 or 402 or 404)
        {
            // A definitive rejection is different from a timeout, conflict, or server error.
            throw new StripeAddonMutationRejectedException(ex);
        }
    }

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

    public async Task<string> CreateAiCreditTopUpCheckoutAsync(Org org, string priceId, long tokens, string successUrl, string cancelUrl, CancellationToken ct)
    {
        var metadata = new Dictionary<string, string>
        {
            ["orgId"] = org.Id.ToString(),
            [AiCreditTopUpMetadataKey] = org.Id.ToString(),
            [AiCreditTopUpTokensMetadataKey] = tokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        var session = await new SessionService(CreateClient()).CreateAsync(new SessionCreateOptions
        {
            Customer = org.StripeCustomerId,
            Mode = "payment",
            LineItems = [new SessionLineItemOptions { Price = priceId, Quantity = 1 }],
            SuccessUrl = successUrl,
            CancelUrl = cancelUrl,
            Metadata = metadata,
            PaymentIntentData = new SessionPaymentIntentDataOptions { Metadata = metadata },
            AutomaticTax = new SessionAutomaticTaxOptions { Enabled = true },
            InvoiceCreation = new SessionInvoiceCreationOptions { Enabled = true },
            CustomerUpdate = string.IsNullOrWhiteSpace(org.StripeCustomerId) ? null : new SessionCustomerUpdateOptions { Address = "auto", Name = "auto" },
        }, cancellationToken: ct);
        return session.Url ?? throw new InvalidOperationException("Stripe checkout session URL missing");
    }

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

        // The controller refuses the tier first (PL-11); this guard keeps a missing id a 422, never a Stripe call.
        var metered = selection?.Profile == "agency";
        var priceId = (metered ? AgencyUsagePricing.PriceId(configuration, AgencyUsagePricing.Base) : BillingPrices.Resolve(configuration, planTier))
            ?? throw new DomainRuleException(BillingPrices.PlanUnavailableCode, BillingPrices.PlanUnavailableMessageKey);

        var metadata = new Dictionary<string, string>
        {
            ["orgId"] = org.Id.ToString(),
            [PlanTierMetadataKey] = planTier.ToString(),
            ["basePriceId"] = priceId,
        };

        if (metered)
        {
            foreach (var code in selection!.Addons.Except(AgencyUsagePricing.Included).Prepend(AgencyUsagePricing.Base))
                await AgencyUsagePricing.ValidateAsync(CreateClient(), configuration, code, cancellationToken);
        }
        if (selection is not null) metadata["commercialConfiguration"] = selection.Fingerprint;
        var options = BuildCommercialCheckoutOptions(org.StripeCustomerId, priceId, successUrl, cancelUrl, metadata, selection,
            code => metered ? AgencyUsagePricing.PriceId(configuration, code) : CommercialPricing.Price(configuration, code, planTier),
            code => metered ? null : CommercialPricing.PerPropertyPrice(configuration, code, planTier), org.CommercialCatalog);
        var service = new SessionService(CreateClient());
        var session = await service.CreateAsync(
            options,
            cancellationToken: cancellationToken);

        return new StripeCheckoutSession(
            session.Id,
            session.Url ?? throw new InvalidOperationException("Stripe checkout session URL missing"),
            planTier);
    }

    public static SessionCreateOptions BuildCommercialCheckoutOptions(string? customerId, string priceId,
        string successUrl, string cancelUrl, Dictionary<string, string> metadata, CommercialSignup? selection,
        Func<string, string?> addonPrice, Func<string, string?>? perPropertyPrice = null, int catalog = CommercialCatalogs.Current)
    {
        if (selection?.Validate(catalog) is not null) throw new ArgumentException("Invalid commercial selection", nameof(selection));
        var options = BuildCheckoutSessionOptions(customerId, priceId, successUrl, cancelUrl, metadata);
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
            if ((agency && AgencyUsagePricing.Included.Contains(code)) || CommercialPricing.IsIncluded(selectedTier, code, catalog)) continue;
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
    /// (Italian VAT, OSS, reverse charge for a non-domestic EU VAT id; fiscale.md S1-S4). Parameters (Stripe API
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
            if (!string.Equals(session.Mode, SubscriptionMode, StringComparison.Ordinal) || string.IsNullOrEmpty(session.Url))
                continue;

            PlanTier? tier = session.Metadata is not null &&
                             session.Metadata.TryGetValue(PlanTierMetadataKey, out var raw) &&
                             PlanCatalog.TryParseTier(raw, out var parsed)
                ? parsed
                : null;
            var metered = session.Metadata?.GetValueOrDefault(AgencyUsagePricing.MetadataKey) == AgencyUsagePricing.Version;
            if (tier is { } quotedTier && (metered || configuration[$"Billing:CheckoutPrices:{quotedTier}"] is not null) &&
                session.Metadata?.GetValueOrDefault("basePriceId") != (metered
                    ? AgencyUsagePricing.PriceId(configuration, AgencyUsagePricing.Base)
                    : BillingPrices.Resolve(configuration, quotedTier)))
                tier = null;
            sessions.Add(new StripeCheckoutSession(session.Id, session.Url, tier,
                session.Metadata?.GetValueOrDefault("commercialConfiguration"), session.SuccessUrl, session.Metadata?.GetValueOrDefault(AgencyUsagePricing.MetadataKey)));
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

        var service = new Stripe.BillingPortal.SessionService();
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

    private Stripe.IStripeClient CreateClient() => injectedClient ?? new Stripe.StripeClient(configuration["Stripe:SecretKey"]);
}
