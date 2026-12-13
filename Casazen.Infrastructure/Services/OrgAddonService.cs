using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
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
/// <para><b>One selection, three places.</b> The webhook trusts a subscription only while its <c>commercialConfiguration</c> metadata equals the fingerprint of the
/// selection stored on the org, and grants an add-on only if the subscription carries its price. So a purchase moves the three together under the org's billing lock:
/// the metadata first (a webhook that sees it before the org is saved finds a different fingerprint and does nothing), then the subscription item, then the org. If the
/// item cannot be added the metadata goes back to the old fingerprint and nothing was bought.</para>
/// <para><b>The charge.</b> The item is added with prorations: the rest of the current period is billed with the next invoice, as the portal does, and the full price from
/// the following period on. An add-on the plan includes has no price: it is only added to the selection.</para>
/// </remarks>
public sealed class OrgAddonService(
    AppDbContext db,
    IStripeBillingService stripe,
    IEntitlementService entitlements,
    IConfiguration configuration,
    ILogger<OrgAddonService> logger) : IOrgAddonService
{
    private const string FingerprintKey = "commercialConfiguration";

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
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.OrgBillingCheckout, orgId.ToString("N")));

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

        var selected = signup with { Addons = [.. signup.Addons, code] };
        if (selected.Validate(org.CommercialCatalog) is not null)
            throw new DomainRuleException("addon_not_offered", "AddonNotOffered");

        var priceId = offer.IncludedInPlan ? null : CommercialPricing.Price(configuration, code, tier);
        var perPropertyId = offer.IncludedInPlan ? null : CommercialPricing.PerPropertyPrice(configuration, code, tier);
        var subscriptionId = org.SubscriptionId!;

        await stripe.SetSubscriptionMetadataAsync(subscriptionId, new Dictionary<string, string> { [FingerprintKey] = selected.Fingerprint }, ct);
        try
        {
            if (priceId is not null)
                await stripe.SetSubscriptionItemQuantityAsync(subscriptionId, priceId, 1, ct);
            if (perPropertyId is not null)
            {
                var properties = await db.Properties.CountAsync(p => p.OrgId == orgId, ct);
                await stripe.SetSubscriptionItemQuantityAsync(subscriptionId, perPropertyId, Math.Max(1, properties), ct);
            }
        }
        catch
        {
            await RestoreAsync(subscriptionId, signup, ct);
            throw;
        }

        org.CommercialSignupJson = selected.Serialize();
        org.CommercialPaidAddonsJson = JsonSerializer.Serialize(paid.Append(code).Distinct(StringComparer.Ordinal).ToArray());
        org.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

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
            if (tier == PlanTier.Starter && addon.Code is not (CommercialAddon.Fiscal or CommercialAddon.Sdi))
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

    private async Task RestoreAsync(string subscriptionId, CommercialSignup previous, CancellationToken ct)
    {
        try
        {
            await stripe.SetSubscriptionMetadataAsync(subscriptionId, new Dictionary<string, string> { [FingerprintKey] = previous.Fingerprint }, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex, "The metadata of subscription {SubscriptionId} could not be put back after an add-on failed: its next webhook will not match the selection of the org", subscriptionId);
        }
    }

    private async Task<Org> LoadOrgAsync(Guid orgId, CancellationToken ct) =>
        await db.Orgs.FirstOrDefaultAsync(o => o.Id == orgId, ct)
        ?? throw new NotFoundException($"Org {orgId} not found") { MessageKey = "OrganizationNotFound" };
}
