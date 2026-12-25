using System.Linq.Expressions;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

/// <summary>Workspace access from the confirmed subscription. Rental-area permissions are evaluated separately for the member.</summary>
public sealed record CommercialEntitlements(bool Active, string[] Modules)
{
    public static CommercialEntitlements Resolve(Org? org, IConfiguration configuration)
    {
        if (org is null || !IsSubscribed(org, configuration))
            return new(false, []);

        var purchased = ReadPaidModules(org.CommercialPaidAddonsJson);
        var modules = CommercialAddon.For(org.CommercialCatalog)
            .Where(module => CommercialPricing.IsEnabled(configuration, module.Code))
            .Where(module => org.CommercialCatalog != CommercialCatalogs.Base31 ||
                Base31Offer.Enabled(configuration, module.Code) && (module.Code != CommercialAddon.Sdi || org.CommercialVatAllowance > 0))
            .Where(module => ContractIncludes(org, module.Code, purchased))
            .Select(module => module.Code)
            .ToArray();
        var enabled = CommercialAddon.EnabledModules(modules, org.CommercialCatalog);
        // SDI transmission uses the fiscal document service, including on the legacy bundled offer.
        if (!enabled.Contains(CommercialAddon.Fiscal))
            enabled = enabled.Where(module => module != CommercialAddon.Sdi).ToArray();
        if (org.CommercialCatalog == CommercialCatalogs.Base31 && Base31Offer.Enabled(configuration, "social"))
            enabled = [.. enabled, "social"];
        if (org.CommercialCatalog == CommercialCatalogs.Base31 && org.PlanTier == PlanTier.Agency &&
            configuration.GetValue<bool>("Features:AgencyBaseCrm") && Base31Offer.Enabled(configuration, "crm") && !enabled.Contains("crm"))
            enabled = [.. enabled, "crm"];
        // The Base plans include the prices; in the earlier offers they came with the revenue module, which also has the reports.
        // Outside the catalog, so that they are never sold, metered or invoiced.
        if (CommercialPricing.IsIncluded(org.PlanTier, CommercialAddon.Pricing, org.CommercialCatalog) || enabled.Contains("revenue"))
            enabled = [.. enabled, CommercialAddon.Pricing];
        // The base offer includes preparation and XML export. Append it after resolving old bundles:
        // a free fiscal module must never imply a paid SDI entitlement.
        if (CommercialPricing.SeparateSdi(configuration) && CommercialPricing.IsEnabled(configuration, CommercialAddon.Fiscal) &&
            !enabled.Contains(CommercialAddon.Fiscal))
            enabled = [.. enabled, CommercialAddon.Fiscal];
        return new(true, enabled);
    }

    private static bool IsSubscribed(Org org, IConfiguration configuration) =>
        HasConfirmedPlan(org) && CurrentHost(org, GraceStart(configuration));

    private static bool ContractIncludes(Org org, string module, string[] purchased) =>
        CommercialPricing.IsIncluded(org.PlanTier, module, org.CommercialCatalog) ||
        (CommercialAddon.AvailableOnTier(org.PlanTier, module, org.CommercialCatalog) && purchased.Contains(module, StringComparer.Ordinal));

    // Printed welcome links are independent of the host UI rollout flag, but require a current CRM contract.
    internal static bool CanCollectWelcomeConsents(Org org, IConfiguration configuration) =>
        IsSubscribed(org, configuration) && ContractIncludes(org, "crm", ReadPaidModules(org.CommercialPaidAddonsJson));

    internal static string[] ReadPaidModules(string? snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot))
            return [];

        try
        {
            return JsonSerializer.Deserialize<string[]>(snapshot) ?? [];
        }
        catch (JsonException)
        {
            // A malformed snapshot grants no extra modules. Other workspaces in a scheduled run can still be processed.
            return [];
        }
    }

    private static readonly Expression<Func<Org, bool>> ConfirmedPlan = org =>
        org.CommercialPaymentConfirmed ||
        // Before commercial onboarding, only the subscription id and status were persisted.
        (org.CommercialSignupJson == null && org.CommercialPaidAddonsJson == null &&
            !string.IsNullOrWhiteSpace(org.SubscriptionId));

    private static readonly Expression<Func<Org, DateTime, bool>> CurrentHostSince = (org, since) =>
        org.IsActive && org.OrgType == OrgType.Host &&
        (org.CommercialCatalog != CommercialCatalogs.Base31 ||
            (org.CommercialPaymentConfirmed && !string.IsNullOrWhiteSpace(org.SubscriptionId) && org.CommercialRoomAllowance > 0 &&
             (org.PlanTier == PlanTier.Starter || org.PlanTier == PlanTier.Agency))) &&
        (org.SubscriptionStatus == SubscriptionStatus.Active || org.SubscriptionStatus == SubscriptionStatus.Trialing ||
            (org.SubscriptionStatus == SubscriptionStatus.PastDue && org.PastDueSince >= since));

    private static readonly Func<Org, bool> Confirmed = ConfirmedPlan.Compile();
    private static readonly Func<Org, DateTime, bool> CurrentHost = CurrentHostSince.Compile();

    internal static bool HasConfirmedPlan(Org org) => Confirmed(org);

    private static DateTime GraceStart(IConfiguration configuration) =>
        DateTime.UtcNow.AddDays(-configuration.GetValue("Billing:PastDueGraceDays", 7));

    internal static IQueryable<Org> ActiveWorkspaces(IQueryable<Org> orgs, IConfiguration configuration)
    {
        // EF compares cached queries by lambda scope. The outer parameter must be distinct from the invoked one.
        var org = Expression.Parameter(typeof(Org), "workspace");
        var cutoff = GraceStart(configuration);
        Expression<Func<DateTime>> since = () => cutoff;
        var current = Expression.Invoke(CurrentHostSince, org, since.Body);
        return orgs.Where(ConfirmedPlan).Where(Expression.Lambda<Func<Org, bool>>(current, org));
    }
}
