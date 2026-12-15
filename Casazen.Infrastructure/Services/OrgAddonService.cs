using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

/// <summary>The Marketplace view of the workspace subscription, its effective modules and recurring prices.</summary>
public sealed class OrgAddonService(
    AppDbContext db,
    IEntitlementService entitlements,
    IConfiguration configuration,
    CommercialAddonPurchaseService purchases) : IOrgAddonService
{
    public async Task<IReadOnlyList<OrgAddonOffer>> ListAsync(Guid orgId, CancellationToken ct = default)
    {
        var org = await LoadOrgAsync(orgId, ct);
        if (CommercialSignup.Read(org.CommercialSignupJson) is not { } signup)
            return [];

        var tier = entitlements.ResolvePaidTier(org);
        var access = CommercialEntitlements.Resolve(org, configuration);
        var metered = await purchases.UsesMeteredAgencyBillingAsync(org, ct);
        return
        [
            .. CommercialAddon.For(org.CommercialCatalog)
                .Where(addon => !CommercialPricing.SeparateFiscalModule(configuration, addon.Code))
                .Where(addon => addon.AppliesTo(signup.RentalType))
                .Where(addon => !CommercialAddon.IsNative(addon.Code, org.CommercialCatalog) || CommercialPricing.IsEnabled(configuration, addon.Code))
                .Select(addon => OfferOf(org, tier, access, addon, metered)),
        ];
    }

    private OrgAddonOffer OfferOf(Org org, PlanTier tier, CommercialEntitlements access, CommercialAddon addon, bool metered)
    {
        var included = CommercialPricing.IsIncluded(tier, addon.Code, org.CommercialCatalog);
        var section = CommercialPricing.Offer(configuration, addon.Code, tier);
        var base31 = org.CommercialCatalog == CommercialCatalogs.Base31;
        var requires = !base31 && addon.Code == CommercialAddon.Sdi ? new[] { CommercialAddon.Fiscal } : [];

        string State(out string? reason)
        {
            reason = null;
            if (access.Modules.Contains(addon.Code))
                return OrgAddonStates.Active;

            if (!access.Active || string.IsNullOrEmpty(org.SubscriptionId) || org.SubscriptionStatus is not (SubscriptionStatus.Active or SubscriptionStatus.Trialing))
                return Blocked(OrgAddonReasons.NoSubscription, out reason);
            if (base31)
                return !included && Base31Offer.Purchasable(configuration, addon.Code)
                    ? OrgAddonStates.Available : Blocked(OrgAddonReasons.NotOffered, out reason);
            if (!CommercialAddon.AvailableOnTier(tier, addon.Code, org.CommercialCatalog))
                return Blocked(OrgAddonReasons.PlanTooLow, out reason);
            if (!CommercialPricing.IsEnabled(configuration, addon.Code) || (!included && (metered ? !AgencyUsagePricing.Available(configuration, addon.Code, org.CommercialCatalog) : CommercialPricing.Price(configuration, addon.Code, tier) is null)))
                return Blocked(OrgAddonReasons.NotOffered, out reason);
            if (requires.Any(required => !access.Modules.Contains(required, StringComparer.Ordinal)))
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
            included ? null : base31 ? Base31Offer.Monthly(addon.Code) : metered ? AgencyUsagePricing.AddonAmount(configuration, addon.Code) : section.GetValue<decimal?>("PriceMonthly"),
            included || base31 || tier == PlanTier.Agency ? null : section.GetValue<decimal?>("PricePerPropertyMonthly"),
            requires,
            addon.Code == CommercialAddon.Sdi ? base31 ? 50 : SdiSendUsage.IncludedMonthlySends(configuration) : null);
    }

    private static string Blocked(string reason, out string? reasonOut)
    {
        reasonOut = reason;
        return OrgAddonStates.Unavailable;
    }

    private async Task<Org> LoadOrgAsync(Guid orgId, CancellationToken ct) =>
        await db.Orgs.FirstOrDefaultAsync(o => o.Id == orgId, ct)
        ?? throw new NotFoundException($"Org {orgId} not found") { MessageKey = "OrganizationNotFound" };
}
