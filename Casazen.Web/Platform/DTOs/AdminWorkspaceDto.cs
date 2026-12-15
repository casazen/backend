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
    public static AdminWorkspaceDto From(AdminWorkspace item, IEntitlementService entitlements)
    {
        var org = item.Org;
        var paidTier = entitlements.ResolvePaidTier(org);
        // Same policy as PATCH /admin/orgs/{id}/plan. The write rechecks it against fresh state.
        var available = PlanCatalog.All
            .Where(p => p.Tier != org.PlanTier &&
                PlanChangePolicy.EvaluateManualChange(org, paidTier, p.Tier) == ManualPlanChangeOutcome.Allowed)
            .Select(p => p.Tier.ToString())
            .ToArray();

        return new AdminWorkspaceDto(
            org.Id, org.Name, org.Slug, org.OrgType.ToString(), org.IsActive, org.ContactEmail, org.CreatedAt,
            item.ActiveMembers, org.PlanTier.ToString(), paidTier.ToString(), entitlements.ResolveEffectiveTier(org).ToString(),
            PlanChangePolicy.HasActiveSubscription(org), available, org.SubscriptionStatus.ToString(),
            org.CurrentPeriodEnd, org.BillingCountry, item.InvoiceCount, org.IsAgency);
    }
}
