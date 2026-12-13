using System.Text.Json;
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
/// <see cref="IOrgAddonService"/>: the add-ons of the commercial offer, bought after the signup from the Marketplace. The signup chose them in one Checkout; this adds one to
/// the subscription the org already pays, the way the portal would, without a second checkout. Only the self-service profiles (owner, long-rent): an agency's add-ons are
/// metered and stay with the billing portal.
/// </summary>
/// <remarks>
/// A session-level billing lock covers a durable purchase journal, a single Stripe subscription mutation,
/// and the database commit. Failed updates are compensated only after reading the actual Stripe state.
/// </remarks>
public sealed class OrgAddonService(
    AppDbContext db,
    IStripeBillingService stripe,
    IEntitlementService entitlements,
    IConfiguration configuration,
    ILogger<OrgAddonService> logger) : IOrgAddonService
{
    public async Task<IReadOnlyList<OrgAddonOffer>> ListAsync(Guid orgId, CancellationToken ct = default)
    {
        var org = await LoadOrgAsync(orgId, ct);
        if (CommercialSignup.Read(org.CommercialSignupJson) is not { } signup)
            return [];

        var tier = entitlements.ResolvePaidTier(org);
        var paid = PaidOf(org);
        return
        [
            .. CommercialAddon.For(org.CommercialCatalog)
                .Where(addon => addon.AppliesTo(signup.RentalType))
                .Select(addon => OfferOf(org, signup, tier, paid, addon)),
        ];
    }

    public async Task<IReadOnlyList<string>> PurchaseAsync(Guid orgId, string code, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("An add-on purchase must own its database transaction.");

        await using var billingLock = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(
            db, PostgresAdvisoryLocks.Scope.OrgBillingCheckout, orgId.ToString("N"), ct)
            ?? throw new DomainConflictException("addon_purchase_pending", "AddonPurchasePending");

        if (await AddonPurchaseJournal.LoadAsync(db, orgId, ct) is { } pending)
        {
            await RecoverAsync(pending, ct);
        }
        if (await AddonPurchaseJournal.IsBlockedAsync(db, orgId, ct))
            throw new DomainConflictException("addon_purchase_pending", "AddonPurchasePending");

        var org = await LoadOrgAsync(orgId, ct);
        await db.Entry(org).ReloadAsync(ct);

        var signup = CommercialSignup.Read(org.CommercialSignupJson)
                     ?? throw new DomainConflictException("addon_no_subscription", "AddonNoSubscription");
        var addon = CommercialAddon.For(org.CommercialCatalog).FirstOrDefault(a => a.Code == code && a.AppliesTo(signup.RentalType))
                    ?? throw new NotFoundException("The add-on is not one of the offer of the organization.") { Code = "addon_unknown", MessageKey = "AddonUnknown" };

        var tier = entitlements.ResolvePaidTier(org);
        var paid = PaidOf(org);
        var offer = OfferOf(org, signup, tier, paid, addon);
        if (offer.State == OrgAddonStates.Active)
            throw new DomainConflictException("addon_already_active", "AddonAlreadyActive");
        if (offer.State == OrgAddonStates.Unavailable)
            throw Refusal(offer);

        var selected = signup with { Addons = [.. signup.Addons.Append(code).Distinct(StringComparer.Ordinal)] };
        if (selected.Validate(org.CommercialCatalog) is not null)
            throw new DomainRuleException("addon_not_offered", "AddonNotOffered");

        var priceId = offer.IncludedInPlan ? null : CommercialPricing.Price(configuration, code, tier);
        var perPropertyId = offer.IncludedInPlan ? null : CommercialPricing.PerPropertyPrice(configuration, code, tier);
        var subscriptionId = org.SubscriptionId!;

        var quantities = new Dictionary<string, long>(StringComparer.Ordinal);
        if (priceId is not null) quantities.Add(priceId, 1);
        if (!offer.IncludedInPlan && CommercialPricing.Offer(configuration, code, tier).GetValue<decimal?>("PricePerPropertyMonthly") > 0
            && perPropertyId is null)
            throw new DomainRuleException("addon_not_offered", "AddonNotOffered");
        if (perPropertyId is not null)
            quantities.Add(perPropertyId, Math.Max(1, await CommercialUsageJob.BilledPropertiesAsync(db, orgId, ct)));

        var before = await stripe.ReadAddonSubscriptionAsync(subscriptionId, ct);
        if (before.Fingerprint != signup.Fingerprint || before.Status is not ("active" or "trialing")
            || (org.StripeCustomerId is not null && org.StripeCustomerId != before.CustomerId)
            || before.Items.GroupBy(i => i.PriceId).Any(g => g.Count() > 1))
            throw new DomainConflictException("addon_purchase_pending", "AddonPurchasePending");

        var purchase = new AddonPurchaseIntent(Guid.NewGuid(), orgId, subscriptionId, code,
            before, quantities, selected.Fingerprint,
            DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).UtcDateTime, false);
        await AddonPurchaseJournal.InsertAsync(db, purchase, ct);

        var rejected = false;
        try
        {
            try
            {
                await stripe.UpdateAddonSubscriptionAsync(subscriptionId, before, quantities, selected.Fingerprint,
                    purchase.Id.ToString("N"), $"addon:{purchase.Id:N}:apply", purchase.ProrationDate, ct);
            }
            catch (StripeAddonMutationRejectedException)
            {
                rejected = true;
                throw;
            }

            var applied = await stripe.ReadAddonSubscriptionAsync(subscriptionId, ct);
            if (!purchase.MatchesApplied(applied))
                throw new InvalidOperationException("Stripe did not confirm the requested add-on state.");

            // The journal is committed before Stripe; deleting it and enabling the add-on must commit together.
            await using var transaction = PostgresAdvisoryLocks.IsSupported(db)
                ? await db.Database.BeginTransactionAsync(ct)
                : null;
            org.CommercialSignupJson = selected.Serialize();
            org.CommercialPaidAddonsJson = JsonSerializer.Serialize(paid.Append(code).Distinct(StringComparer.Ordinal).ToArray());
            org.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await AddonPurchaseJournal.DeleteAsync(db, purchase, ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
        }
        catch (Exception)
        {
            db.ChangeTracker.Clear();
            // The request may be cancelled, or COMMIT may have succeeded despite a lost response.
            // Read the durable journal before doing any compensating write.
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                var outstanding = PostgresAdvisoryLocks.IsSupported(db)
                    ? await AddonPurchaseJournal.LoadAsync(db, orgId, recovery.Token)
                    : purchase;
                if (outstanding is not null)
                {
                    if (rejected)
                    {
                        var actual = await stripe.ReadAddonSubscriptionAsync(subscriptionId, recovery.Token);
                        if (purchase.MatchesBefore(actual))
                            await AddonPurchaseJournal.DeleteAsync(db, purchase, recovery.Token);
                    }
                    else
                        await RecoverAsync(outstanding, recovery.Token);
                }
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex, "Add-on purchase {PurchaseId} of org {OrgId} requires recovery", purchase.Id, orgId);
            }
            throw;
        }

        logger.LogInformation(
            "Add-on {Code} added to the subscription {SubscriptionId} of org {OrgId} (included in the plan: {Included})",
            code, subscriptionId, orgId, offer.IncludedInPlan);
        return CommercialAddon.EnabledModules(PaidOf(org), org.CommercialCatalog);
    }

    private OrgAddonOffer OfferOf(Org org, CommercialSignup signup, PlanTier tier, string[] paid, CommercialAddon addon)
    {
        var included = CommercialPricing.IsIncluded(tier, addon.Code, org.CommercialCatalog);
        var section = CommercialPricing.Offer(configuration, addon.Code, tier);
        var requires = addon.Code == CommercialAddon.Sdi ? new[] { CommercialAddon.Fiscal } : [];

        string State(out string? reason)
        {
            reason = null;
            if (CommercialAddon.Grants(org, addon.Code))
                return OrgAddonStates.Active;

            if (!GoodStanding(org))
                return Blocked(OrgAddonReasons.NoSubscription, out reason);
            if (signup.Profile == "agency")
                return Blocked(OrgAddonReasons.NotSelfService, out reason);
            if (tier == PlanTier.Starter)
                return Blocked(OrgAddonReasons.PlanTooLow, out reason);
            if (!CommercialPricing.IsEnabled(configuration, addon.Code) || (!included && CommercialPricing.Price(configuration, addon.Code, tier) is null))
                return Blocked(OrgAddonReasons.NotOffered, out reason);
            if (requires.Any(required => !paid.Contains(required, StringComparer.Ordinal)))
                return Blocked(OrgAddonReasons.RequiresOther, out reason);

            return OrgAddonStates.Available;
        }

        var state = State(out var why);
        return new OrgAddonOffer(
            addon.Code,
            addon.Context,
            state,
            why,
            included,
            included ? null : section.GetValue<decimal?>("PriceMonthly"),
            included ? null : section.GetValue<decimal?>("PricePerPropertyMonthly"),
            requires,
            addon.Code == CommercialAddon.Sdi ? SdiSendUsage.IncludedMonthlySends(configuration) : null);
    }

    private static string Blocked(string reason, out string? reasonOut)
    {
        reasonOut = reason;
        return OrgAddonStates.Unavailable;
    }

    private static DomainException Refusal(OrgAddonOffer offer) => offer.Reason switch
    {
        OrgAddonReasons.NoSubscription => new DomainConflictException("addon_no_subscription", "AddonNoSubscription"),
        OrgAddonReasons.PlanTooLow => new DomainRuleException("addon_plan_too_low", "AddonPlanTooLow"),
        OrgAddonReasons.NotSelfService => new DomainRuleException("addon_not_self_service", "AddonNotSelfService"),
        OrgAddonReasons.RequiresOther => new DomainRuleException("addon_requires_other", "AddonRequiresOther", string.Join(", ", offer.Requires)),
        _ => new DomainRuleException("addon_not_offered", "AddonNotOffered"),
    };

    private static bool GoodStanding(Org org) =>
        org.CommercialPaymentConfirmed
        && !string.IsNullOrWhiteSpace(org.SubscriptionId)
        && org.SubscriptionStatus is SubscriptionStatus.Active or SubscriptionStatus.Trialing;

    private static string[] PaidOf(Org org) => JsonSerializer.Deserialize<string[]>(org.CommercialPaidAddonsJson ?? "[]") ?? [];

    public async Task RecoverPendingPurchasesAsync(CancellationToken ct = default)
    {
        foreach (var orgId in await AddonPurchaseJournal.ListAsync(db, ct))
        {
            ct.ThrowIfCancellationRequested();
            await using var billingLock = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(
                db, PostgresAdvisoryLocks.Scope.OrgBillingCheckout, orgId.ToString("N"), ct);
            if (billingLock is null) continue;
            try
            {
                if (await AddonPurchaseJournal.LoadAsync(db, orgId, ct) is { } pending)
                    await RecoverAsync(pending, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogCritical(ex, "Add-on recovery of org {OrgId} failed; journal retained", orgId);
            }
        }
    }

    private async Task RecoverAsync(AddonPurchaseIntent purchase, CancellationToken ct)
    {
        var org = await db.Orgs.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(o => o.Id == purchase.OrgId, ct);
        if (org.SubscriptionId != purchase.SubscriptionId ||
            CommercialSignup.Read(org.CommercialSignupJson)?.Fingerprint != purchase.Before.Fingerprint)
            throw new InvalidOperationException("The local commercial configuration changed during add-on recovery.");

        var actual = await stripe.ReadAddonSubscriptionAsync(purchase.SubscriptionId, ct);
        if (purchase.MatchesBefore(actual))
        {
            // A successful compensation may have lost its response. An unchanged, still-pending
            // apply is ambiguous: do not replay a failed purchase or release the guard automatically.
            if (purchase.Compensating)
                await AddonPurchaseJournal.MarkRestoredAsync(db, purchase, ct);
            else
                logger.LogWarning("Add-on purchase {PurchaseId} has an ambiguous Stripe outcome; journal retained", purchase.Id);
            return;
        }

        if (!purchase.MatchesApplied(actual))
            throw new InvalidOperationException("Stripe changed independently; manual add-on recovery required.");

        var previousQuantities = purchase.Quantities.Keys.ToDictionary(
            key => key, key => purchase.Before.Items.SingleOrDefault(i => i.PriceId == key)?.Quantity ?? 0L,
            StringComparer.Ordinal);
        await AddonPurchaseJournal.MarkCompensatingAsync(db, purchase, ct);
        await stripe.UpdateAddonSubscriptionAsync(purchase.SubscriptionId, actual, previousQuantities,
            purchase.Before.Fingerprint, purchase.Before.PurchaseId, $"addon:{purchase.Id:N}:compensate",
            purchase.ProrationDate, ct);
        var restored = await stripe.ReadAddonSubscriptionAsync(purchase.SubscriptionId, ct);
        if (!purchase.MatchesBefore(restored))
            throw new InvalidOperationException("Stripe compensation could not be verified.");

        // Keep the journal for a billing review of prorations even after recurring items are restored.
        await AddonPurchaseJournal.MarkRestoredAsync(db, purchase, ct);
    }

    private async Task<Org> LoadOrgAsync(Guid orgId, CancellationToken ct) =>
        await db.Orgs.FirstOrDefaultAsync(o => o.Id == orgId, ct)
        ?? throw new NotFoundException($"Org {orgId} not found") { MessageKey = "OrganizationNotFound" };
}
