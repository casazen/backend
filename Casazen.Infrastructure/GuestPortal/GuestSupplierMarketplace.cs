using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.GuestPortal;

public sealed class GuestSupplierMarketplace(
    AppDbContext db, GuestSupplierOrders orders, ISupplierComuneMatcher comuneMatcher, ISupplierMatchService matcher)
{
    private const int SupplierPage = 50;
    private const int SearchPage = 30;
    private const int RecommendedPage = 24;
    private const int SupplierServicesPage = 100;
    private const int DescriptionChars = 500;

    private static readonly GuestSupplierOrderState[] BoughtStates =
        [GuestSupplierOrderState.Accepted, GuestSupplierOrderState.Completed, GuestSupplierOrderState.Released];

    public async Task<MarketplaceView?> BrowseAsync(
        Guid hostOrgId, Property property, Guid? supplierOrgId, string? term, int commissionBasisPoints, CancellationToken ct)
    {
        var allowsRegional = await orders.AllowsRegionalSuppliersAsync(hostOrgId, property.Id, ct);
        var listings = orders.ManagementListings(hostOrgId, property.Id, allowsRegional).Where(x => !x.HostOrigin);
        var profiles = await db.SupplierProfiles.AsNoTracking()
            .Where(p => listings.Any(x => x.OrgId == p.OrgId)).ToListAsync(ct);
        var distances = await comuneMatcher.MatchingDistancesAsync(profiles, [ComuneTarget.ForProperty(property)], ct);
        var local = profiles.Where(p => distances.ContainsKey(p.OrgId)).ToList();
        if (supplierOrgId is { } wanted && local.All(p => p.OrgId != wanted))
            return null;

        var localIds = local.Select(p => p.OrgId).ToArray();
        var scores = await matcher.ScoresAsync(local, ServiceRequestUrgency.Normal, ct);
        var brands = await db.Orgs.AsNoTracking().Where(o => localIds.Contains(o.Id))
            .Select(o => new { o.Id, o.DisplayName, o.LogoUrl }).ToDictionaryAsync(o => o.Id, ct);
        var listed = await listings.Where(x => localIds.Contains(x.OrgId)).ToListAsync(ct);

        var suppliers = local.Select(profile =>
        {
            var brand = brands.GetValueOrDefault(profile.OrgId);
            var name = string.IsNullOrWhiteSpace(brand?.DisplayName) ? profile.LegalName : brand.DisplayName.Trim();
            return new SupplierRow(profile, name, HttpsUrl(brand?.LogoUrl), scores.TryGetValue(profile.OrgId, out var score) ? score : (int?)null);
        }).ToList();
        var byOrg = suppliers.ToDictionary(s => s.Profile.OrgId);
        var servicesCount = listed.GroupBy(x => x.OrgId).ToDictionary(g => g.Key, g => g.Count());

        bool Matches(string? value) => term is null || (value?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false);

        var shownSuppliers = suppliers
            .Where(s => supplierOrgId is null ? Matches(s.Name) || Matches(s.Profile.LegalName) : s.Profile.OrgId == supplierOrgId)
            .OrderBy(s => distances[s.Profile.OrgId])
            .ThenByDescending(s => s.Score ?? -1)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Profile.OrgId)
            .Take(term is null ? SupplierPage : SearchPage)
            .Select(s => new SupplierCard(s.Profile.OrgId, s.Name, s.LogoUrl, FirstPhoto(s.Profile.PhotoUrlsJson),
                servicesCount.GetValueOrDefault(s.Profile.OrgId), s.Score))
            .ToList();

        var candidates = listed
            .Where(x => supplierOrgId is null || x.OrgId == supplierOrgId)
            .Where(x => term is null || Matches(x.Name) || Matches(x.Supplier) || Matches(byOrg[x.OrgId].Name))
            .ToList();
        var candidateIds = candidates.Select(x => x.Id).ToArray();
        var purchases = await (
            from o in db.GuestSupplierOrders.AsNoTracking()
            join offer in db.GuestSupplierOffers.AsNoTracking() on o.OfferId equals offer.Id
            where !o.HostOrigin && BoughtStates.Contains(o.State) && candidateIds.Contains(offer.ServiceId)
            group o by offer.ServiceId into bought
            select new { ServiceId = bought.Key, Count = bought.Count() }).ToDictionaryAsync(x => x.ServiceId, x => x.Count, ct);

        var page = candidates
            .OrderBy(x => distances[x.OrgId])
            .ThenByDescending(x => byOrg[x.OrgId].Score ?? -1)
            .ThenByDescending(x => purchases.GetValueOrDefault(x.Id))
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Id)
            .Take(supplierOrgId is not null ? SupplierServicesPage : term is not null ? SearchPage : RecommendedPage)
            .ToList();
        var pageIds = page.Select(x => x.Id).ToArray();
        var details = await orders.Listings(hostOrgId, property.Id, allowsRegional).AsNoTracking().Where(s => pageIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Summary, s.Description, s.PhotoUrlsJson, s.DurationMinutes, s.PriceFromCents, s.PriceUnit, s.RequiresQuote })
            .ToDictionaryAsync(s => s.Id, ct);
        var configured = (await db.GuestSupplierOffers.AsNoTracking()
                .Where(x => x.HostOrgId == hostOrgId && x.PropertyId == property.Id && pageIds.Contains(x.ServiceId))
                .Select(x => new { x.ServiceId, x.Enabled }).ToListAsync(ct))
            .GroupBy(x => x.ServiceId).ToDictionary(g => g.Key, g => g.Any(x => x.Enabled));

        var services = page.Select(x =>
        {
            var supplier = byOrg[x.OrgId];
            var detail = details.GetValueOrDefault(x.Id);
            return new ServiceCard(x.Id, x.Name, x.Category, x.OrgId, supplier.Name, supplier.LogoUrl,
                Truncate(Blank(detail?.Summary) ?? Blank(detail?.Description), DescriptionChars), FirstPhoto(detail?.PhotoUrlsJson),
                detail is null ? null : SupplierServiceForRequest.EstimateOf(detail.RequiresQuote, detail.PriceUnit, detail.PriceFromCents),
                detail?.RequiresQuote ?? false, detail?.DurationMinutes, purchases.GetValueOrDefault(x.Id), supplier.Score,
                commissionBasisPoints, configured.ContainsKey(x.Id), configured.GetValueOrDefault(x.Id), property.Currency);
        }).ToList();

        return new MarketplaceView(shownSuppliers, services);
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string? Truncate(string? text, int max) => text is null || text.Length <= max ? text : text[..max].TrimEnd();

    private static string? HttpsUrl(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;

    private static string? FirstPhoto(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var urls = JsonSerializer.Deserialize<string?[]>(json);
            return urls is { Length: > 0 } ? HttpsUrl(urls[0]) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record SupplierRow(SupplierProfile Profile, string Name, string? LogoUrl, int? Score);

    public sealed record MarketplaceView(IReadOnlyList<SupplierCard> Suppliers, IReadOnlyList<ServiceCard> Services);

    public sealed record SupplierCard(Guid OrgId, string Name, string? LogoUrl, string? PhotoUrl, int ServicesCount, int? RankingScore);

    public sealed record ServiceCard(
        Guid Id, string Name, string Category, Guid SupplierOrgId, string SupplierName, string? SupplierLogoUrl, string? Description,
        string? PhotoUrl, int? PriceFromCents, bool PriceOnQuote, int? DurationMinutes, int PurchaseCount, int? RankingScore,
        int CommissionBasisPoints, bool Configured, bool Enabled, string Currency);
}
