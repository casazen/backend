using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Billing.Services;

// Price list 3.8 sells Host Base and Agency Base with no maximum number of properties. The stored PlanTier values keep their identity
// (Starter is Host Base, Agency is Agency Base) so no row, Stripe metadata or job argument changes; Pro and Scale remain only for the orgs
// that bought them. What an org may activate is still the entitlement's decision.
public static class PlanCatalogV38
{
    public const string HostBase = "Host Base";
    public const string AgencyBase = "Agency Base";

    public const string HostAudience = "host";
    public const string AgencyAudience = "agency";

    public sealed record Plan(PlanTier Tier, string DisplayName, string Audience, bool Legacy, string DescriptionKey);

    public static Plan For(PlanTier tier) => tier switch
    {
        PlanTier.Starter => new(tier, HostBase, HostAudience, false, "PlanDescription_HostBase"),
        PlanTier.Agency => new(tier, AgencyBase, AgencyAudience, false, "PlanDescription_AgencyBase"),
        _ => new(tier, tier.ToString(), HostAudience, true, $"PlanDescription_{tier}"),
    };

    public static bool IsLegacy(PlanTier tier) => For(tier).Legacy;

    public static string DisplayName(PlanTier tier) => For(tier).DisplayName;
}
