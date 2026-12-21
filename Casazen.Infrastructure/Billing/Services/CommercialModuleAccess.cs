using System.Linq.Expressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

/// <summary>Checks the workspace owning a public resource or background operation, even without a request tenant.</summary>
public static class CommercialModuleAccess
{
    private static readonly IConfiguration Defaults = new ConfigurationBuilder().Build();

    private static readonly Expression<Func<Org, Org>> BillingFields = org => new Org
    {
        Id = org.Id,
        OrgType = org.OrgType,
        IsActive = org.IsActive,
        PlanTier = org.PlanTier,
        SubscriptionStatus = org.SubscriptionStatus,
        SubscriptionId = org.SubscriptionId,
        PastDueSince = org.PastDueSince,
        CommercialCatalog = org.CommercialCatalog,
        CommercialRoomAllowance = org.CommercialRoomAllowance,
        CommercialVatAllowance = org.CommercialVatAllowance,
        CommercialSignupJson = org.CommercialSignupJson,
        CommercialPaymentConfirmed = org.CommercialPaymentConfirmed,
        CommercialPaidAddonsJson = org.CommercialPaidAddonsJson,
    };

    public static async Task<Guid[]> EligibleIdsAsync(IQueryable<Org> candidates, string module, IConfiguration? configuration, CancellationToken ct = default)
    {
        var orgs = await CommercialEntitlements.ActiveWorkspaces(candidates, configuration ?? Defaults)
            .AsNoTracking().Select(BillingFields).ToListAsync(ct);
        return orgs.Where(org => Allows(org, module, configuration)).Select(org => org.Id).ToArray();
    }

    // Direct booking is included in every eligible tier. Keep this subquery in SQL so pagination, property
    // lookups and platform-wide public searches apply the same rule without materializing tenant ids.
    private static readonly PlanTier[] BookingTiers = Enum.GetValues<PlanTier>()
        .Where(tier => CommercialPricing.IsIncluded(tier, "direct-booking")).ToArray();

    public static IQueryable<Property> OnBookingSites(this IQueryable<Property> properties, AppDbContext db, IConfiguration? configuration)
    {
        var orgIds = WithBookingSites(db.Orgs, configuration).Select(org => org.Id);
        return properties.Where(property => orgIds.Contains(property.OrgId));
    }

    internal static IQueryable<Org> WithBookingSites(IQueryable<Org> orgs, IConfiguration? configuration) =>
        CommercialEntitlements.ActiveWorkspaces(orgs, configuration ?? Defaults).Where(org =>
            org.CommercialCatalog == CommercialCatalogs.Base31
                ? org.PlanTier == PlanTier.Starter || org.PlanTier == PlanTier.Agency
                : BookingTiers.Contains(org.PlanTier));

    public static bool Allows(Org? org, string module, IConfiguration? configuration) =>
        CommercialEntitlements.Resolve(org, configuration ?? Defaults).Modules.Contains(module, StringComparer.Ordinal);

    public static string? ThreadModule(MessageThreadSource source) => source switch
    {
        MessageThreadSource.Ota or MessageThreadSource.OtaReview => CommercialAddon.Channels,
        MessageThreadSource.Storefront or MessageThreadSource.Review => "direct-booking",
        _ => null,
    };

    public static async Task<bool> HasAsync(AppDbContext db, Guid orgId, string module, IConfiguration? configuration, CancellationToken ct = default) =>
        (await ResolveAsync(db, orgId, configuration, ct)).Modules.Contains(module, StringComparer.Ordinal);

    public static async Task<CommercialEntitlements> ResolveAsync(AppDbContext db, Guid orgId, IConfiguration? configuration, CancellationToken ct = default)
    {
        var org = await db.Orgs.AsNoTracking().Where(org => org.Id == orgId).Select(BillingFields).FirstOrDefaultAsync(ct);
        return CommercialEntitlements.Resolve(org, configuration ?? Defaults);
    }
}
