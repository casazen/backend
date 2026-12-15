using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Services;

public sealed record StripeCheckoutSession(string Id, string Url, PlanTier? PlanTier, string? ConfigurationKey = null, string? ReturnUrl = null, string? AgencyBilling = null);

public sealed record StripeSubscriptionSummary(string Id, string Status);

public sealed record StripeTaxRateSummary(string Id, string? Country, decimal? EffectivePercentage, string? Jurisdiction);

public sealed record StripeCustomerTaxId(string Type, string Value, string? VerificationStatus);

public interface IStripeBillingService
{
    Task<long> CollectedInvoiceAmountAsync(string invoiceId, CancellationToken ct = default);

    Task ReportAgencyUnitsAsync(string customerId, string eventName, int units, DateTime timestamp, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Sets the quantity of the item of <paramref name="priceId"/> on the subscription, adding the item when it is missing. A quantity of zero removes it.</summary>
    Task SetSubscriptionItemQuantityAsync(string subscriptionId, string priceId, long quantity, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>One-off Checkout of an AI credit top-up (DEC-GEN-90): the webhook adds <paramref name="tokens"/> once the payment is made.</summary>
    Task<string> CreateAiCreditTopUpCheckoutAsync(Org org, string priceId, long tokens, string successUrl, string cancelUrl, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Sets the given keys of the metadata of the subscription; the other keys stay as they are.</summary>
    Task SetSubscriptionMetadataAsync(string subscriptionId, IReadOnlyDictionary<string, string> metadata, CancellationToken ct) => throw new NotSupportedException();

    Task<string> EnsureCustomerAsync(Org org, CancellationToken cancellationToken = default);

    Task<StripeCheckoutSession> CreateCheckoutSessionAsync(Org org, PlanTier planTier, string successUrl, string cancelUrl, CancellationToken cancellationToken = default);

    Task<StripeCheckoutSession> CreateCommercialCheckoutSessionAsync(Org org, PlanTier planTier, string successUrl, string cancelUrl, CommercialSignup selection, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    Task<IReadOnlyList<StripeCheckoutSession>> ListOpenCheckoutSessionsAsync(string customerId, CancellationToken cancellationToken = default);

    Task ExpireCheckoutSessionAsync(string sessionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StripeSubscriptionSummary>> ListSubscriptionsAsync(string customerId, CancellationToken cancellationToken = default);

    Task<string> CreatePortalSessionAsync(Org org, string returnUrl, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StripeTaxRateSummary>> GetTaxRatesAsync(IReadOnlyCollection<string> taxRateIds, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StripeCustomerTaxId>> ListCustomerTaxIdsAsync(string customerId, CancellationToken cancellationToken = default);

    PlanTier? MapPriceIdToTier(string? priceId);
}
