using Casazen.Core.Services;

namespace Casazen.Web.DTOs.Admin;

public sealed record AdminWorkspaceDto(
    Guid Id,
    string Name,
    string Slug,
    string OrgType,
    bool IsActive,
    string ContactEmail,
    DateTime CreatedAt,
    int ActiveMembers,
    string PlanTier,
    string PaidTier,
    string EffectiveTier,
    bool ManagedByStripe,
    string[] AvailablePlanTiers,
    string SubscriptionStatus,
    DateTime? CurrentPeriodEnd,
    string? BillingCountry,
    int InvoiceCount,
    bool IsAgency = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PlanName { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyPlan { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LongRentInternal { get; init; }

    public static AdminWorkspaceDto From(AdminWorkspace item, IEntitlementService entitlements, Casazen.Core.Features.IFeatureFlags? flags = null)
    {
        var v38 = Casazen.Web.Billing.Mapping.PlanCatalogV38Mapping.Enabled(flags);
        var org = item.Org;
        var paidTier = entitlements.ResolvePaidTier(org);
        // Same policy as PATCH /admin/orgs/{id}/plan. The write rechecks it against fresh state.
        var available = PlanCatalog.All
            .Where(p => p.Tier != org.PlanTier && !(v38 && Casazen.Core.Billing.Services.PlanCatalogV38.IsLegacy(p.Tier)) &&
                PlanChangePolicy.EvaluateManualChange(org, paidTier, p.Tier) == ManualPlanChangeOutcome.Allowed)
            .Select(p => p.Tier.ToString())
            .ToArray();

        return new AdminWorkspaceDto(
            org.Id, org.Name, org.Slug, org.OrgType.ToString(), org.IsActive, org.ContactEmail, org.CreatedAt,
            item.ActiveMembers, org.PlanTier.ToString(), paidTier.ToString(), entitlements.ResolveEffectiveTier(org).ToString(),
            PlanChangePolicy.HasActiveSubscription(org), available, org.SubscriptionStatus.ToString(),
            org.CurrentPeriodEnd, org.BillingCountry, item.InvoiceCount, org.IsAgency)
        {
            PlanName = v38 ? Casazen.Core.Billing.Services.PlanCatalogV38.DisplayName(org.PlanTier) : null,
            LegacyPlan = v38 ? Casazen.Core.Billing.Services.PlanCatalogV38.IsLegacy(org.PlanTier) : null,
            LongRentInternal = flags?.IsEnabled(Casazen.Core.Features.FeatureFlags.LongRentInternal) == true ? org.LongRentInternal : null,
        };
    }
}
