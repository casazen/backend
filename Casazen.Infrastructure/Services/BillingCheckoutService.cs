using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// Stripe Checkout of a paid plan with at most one subscription per org (A1-10). Checkouts of one org run one at a
/// time under a PostgreSQL advisory lock (double click, two tabs, two API instances). Before creating a session the
/// org's subscriptions are read from Stripe too: a checkout paid a moment ago in another tab may not have reached
/// the webhook yet. An open session for the same tier is reused; open sessions for another tier are expired.
/// </summary>
public sealed class BillingCheckoutService(
    AppDbContext dbContext,
    IStripeBillingService stripeBillingService,
    ILogger<BillingCheckoutService> logger,
    IConfiguration configuration) : IBillingCheckoutService
{
    public Task<string> StartCheckoutAsync(Guid orgId, PlanTier planTier, string successUrl, string cancelUrl, CancellationToken cancellationToken = default) =>
        StartCheckoutCoreAsync(orgId, planTier, successUrl, cancelUrl, cancellationToken, null);

    public Task<string> StartCommercialCheckoutAsync(Guid orgId, PlanTier planTier, string successUrl, string cancelUrl, CommercialSignup selection, CancellationToken cancellationToken = default) =>
        StartCheckoutCoreAsync(orgId, planTier, successUrl, cancelUrl, cancellationToken, selection);

    private async Task<string> StartCheckoutCoreAsync(Guid orgId, PlanTier planTier, string successUrl, string cancelUrl, CancellationToken cancellationToken, CommercialSignup? selection)
    {
        // The lock is held until commit or rollback, Stripe calls included: the next checkout of the org waits and
        // then sees the customer id and the session created here. Disposing without commit rolls back.
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            dbContext,
            cancellationToken,
            (PostgresAdvisoryLocks.Scope.OrgPropertySlot, orgId.ToString("N")),
            (PostgresAdvisoryLocks.Scope.OrgBillingCheckout, orgId.ToString("N")));

        var org = await dbContext.Orgs.FirstOrDefaultAsync(o => o.Id == orgId, cancellationToken)
            ?? throw new NotFoundException($"Org {orgId} not found") { MessageKey = "OrganizationNotFound" };
        await dbContext.Entry(org).ReloadAsync(cancellationToken);

        if (BillingSubscriptionPolicy.BlocksNewCheckout(org))
        {
            logger.LogInformation(
                "Checkout refused for org {OrgId}: subscription {SubscriptionId} is {SubscriptionStatus}",
                org.Id,
                org.SubscriptionId,
                org.SubscriptionStatus);
            throw AlreadySubscribed();
        }

        if (org.CommercialCatalog == CommercialCatalogs.Base31)
        {
            if (selection is null || !Base31Offer.CanSell(configuration, selection) ||
                planTier.ToString() != selection.PlanTier ||
                !Base31Offer.SameProfile(CommercialSignup.Read(org.CommercialSignupJson), selection) ||
                selection.Rooms < await CommercialUsageJob.BilledPropertiesAsync(dbContext, orgId, cancellationToken))
                throw new DomainConflictException("commercial_quote_changed", "CommercialQuoteChanged");
        }

        StripeCheckoutSession? reusable = null;
        if (string.IsNullOrWhiteSpace(org.StripeCustomerId))
        {
            org.StripeCustomerId = await stripeBillingService.EnsureCustomerAsync(org, cancellationToken);
            org.UpdatedAt = DateTime.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        else
        {
            await EnsureNoSubscriptionOnStripeAsync(org, cancellationToken);
            reusable = await SettleOpenSessionsAsync(org, planTier, successUrl, cancelUrl, selection, cancellationToken);
        }

        var session = reusable ?? (selection is null
            ? await stripeBillingService.CreateCheckoutSessionAsync(org, planTier, successUrl, cancelUrl, cancellationToken)
            : await stripeBillingService.CreateCommercialCheckoutSessionAsync(org, planTier, successUrl, cancelUrl, selection, cancellationToken));

        // The signed subscription must match the final choice. Only replace a draft after settling
        // earlier Stripe sessions and ruling out a payment still awaiting its webhook.
        if (org.CommercialCatalog == CommercialCatalogs.Base31)
        {
            org.CommercialSignupJson = selection!.Serialize();
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        logger.LogInformation(
            "Checkout session {SessionId} for org {OrgId}, tier {PlanTier} ({Outcome})",
            session.Id,
            org.Id,
            planTier,
            reusable is null ? "created" : "reused");
        return session.Url;
    }

    private async Task EnsureNoSubscriptionOnStripeAsync(Org org, CancellationToken cancellationToken)
    {
        var subscriptions = await stripeBillingService.ListSubscriptionsAsync(org.StripeCustomerId!, cancellationToken);
        var live = subscriptions.FirstOrDefault(s => BillingSubscriptionPolicy.BlocksNewCheckout(s.Status));
        if (live is null)
            return;

        logger.LogWarning(
            "Checkout refused for org {OrgId}: Stripe subscription {SubscriptionId} is {StripeStatus} but the org stores {SubscriptionStatus} (webhook pending?)",
            org.Id,
            live.Id,
            live.Status,
            org.SubscriptionStatus);
        throw AlreadySubscribed();
    }

    /// <summary>
    /// Returns an open session for <paramref name="planTier"/> to reuse, and expires every other open session of the
    /// customer so that at most one checkout can be completed.
    /// </summary>
    private async Task<StripeCheckoutSession?> SettleOpenSessionsAsync(Org org, PlanTier planTier, string successUrl, string cancelUrl, CommercialSignup? selection, CancellationToken cancellationToken)
    {
        var open = await stripeBillingService.ListOpenCheckoutSessionsAsync(org.StripeCustomerId!, cancellationToken);
        if (open.Count == 0) return null;
        var quote = selection is null ? null : StripeBillingService.Quote(configuration, org, planTier, successUrl, cancelUrl, selection);
        var reusable = open.FirstOrDefault(s => s.PlanTier == planTier &&
            s.ConfigurationKey == quote?.Metadata[StripeBillingService.QuoteKey] &&
            (selection is null || s.ReturnUrl == successUrl) &&
            s.AgencyBilling == quote?.Metadata.GetValueOrDefault(AgencyUsagePricing.MetadataKey));

        foreach (var session in open.Where(s => !ReferenceEquals(s, reusable)))
        {
            await stripeBillingService.ExpireCheckoutSessionAsync(session.Id, cancellationToken);
            logger.LogInformation("Expired checkout session {SessionId} of org {OrgId}", session.Id, org.Id);
        }

        return reusable;
    }

    private static DomainConflictException AlreadySubscribed() =>
        new(BillingSubscriptionPolicy.AlreadySubscribedCode, BillingSubscriptionPolicy.AlreadySubscribedMessageKey);
}
