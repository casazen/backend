using System.Text.Json;
using System.Text.Json.Nodes;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Infrastructure.Email;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class MarketingStudio
{
    private const int PortfolioPhotoMax = 60;
    private const int PortfolioHighlights = 12;
    private const int PortfolioNoteMax = 600;

    public bool MediaLibraryEnabled => ContentStudioEnabled && flags?.IsEnabled(FeatureFlags.MarketingMediaLibrary) == true;

    // What a content speaks about: one home, the whole collection of the org's homes («Tutte le case»), or an event or the host's brand
    // without any home («Nessuna casa»).
    internal sealed record MarketingSubject(Property? Property, string Name, List<string> Photos, IReadOnlyList<Property> Homes, Org? Org,
        string? Kind = null)
    {
        public bool IsBrand => Kind == MarketingSubjectKinds.Brand;
        public bool IsPortfolio => Property is null && !IsBrand;
    }

    private const string PortfolioRule = """

        The content speaks for the whole collection of homes in portfolio, not for one of them: never present one home as the only one,
        and name places only from portfolio.places.
        """;

    private const string BrandRule = """

        The content is about the event or the brand named in the brief, not about a home: never describe or promote a specific home, its rooms
        or a stay in one, and never invent offers, prices or dates. The host is brand.name.
        """;

    // A content for all the homes, or for no home, reaches every guest of the org at the send, so only who manages the whole org may write one.
    private async Task<MarketingSubject> SubjectAsync(HostScope scope, Guid? propertyId, string? kind, CancellationToken ct)
    {
        kind = MarketingSubjectKinds.Normalize(kind);
        if (kind is not null && (kind != MarketingSubjectKinds.Brand || propertyId is not null)) throw Invalid(MarketingSubjectKinds.InvalidCode);
        if (propertyId is { } id)
        {
            var property = await db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope).AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct)
                ?? throw Invalid("property_not_found");
            return OfProperty(property);
        }

        if (!AllHomesEnabled) throw Invalid("property_not_found");
        MarketingScope.RequireOrgWide(scope);
        return kind is null ? await PortfolioAsync(scope.OrgId, ct) : await BrandAsync(scope.OrgId, ct);
    }

    // A content already written keeps its subject even if the flag was turned off since: only new ones need it.
    private async Task<MarketingSubject> SubjectOfAsync(MarketingAsset asset, CancellationToken ct)
    {
        if (asset.PropertyId is { } propertyId)
            return OfProperty(await db.Properties.AsNoTracking().SingleAsync(p => p.Id == propertyId && p.OrgId == asset.OrgId, ct));
        return asset.SubjectKind == MarketingSubjectKinds.Brand ? await BrandAsync(asset.OrgId, ct) : await PortfolioAsync(asset.OrgId, ct);
    }

    private static MarketingSubject OfProperty(Property property) => new(property, property.Name, PropertyMedia(property), [property], null);

    private async Task<MarketingSubject> PortfolioAsync(Guid orgId, CancellationToken ct)
    {
        var org = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == orgId, ct);
        var homes = await db.Properties.AsNoTracking()
            .Where(p => p.OrgId == orgId && p.IsActive && p.RentalMode == RentalMode.Short)
            .OrderBy(p => p.CreatedAt).ThenBy(p => p.Name).ToListAsync(ct);
        return new MarketingSubject(null, BrandOf(org), PortfolioPhotos(org, homes), homes, org);
    }

    // Only the org's own cover image: the host picks the pictures of the event or of the brand from the library.
    private async Task<MarketingSubject> BrandAsync(Guid orgId, CancellationToken ct)
    {
        var org = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == orgId, ct);
        return new MarketingSubject(null, BrandOf(org), IsPublicUrl(org.HeroImageUrl) ? [org.HeroImageUrl!] : [], [], org, MarketingSubjectKinds.Brand);
    }

    internal static string BrandOf(Org org) =>
        GuestEmailBranding.CleanName(org.DisplayName) ?? GuestEmailBranding.CleanName(org.Name) ?? org.Name;

    // One photo of each home in turn, so the first ones (the cover of an e-mail, the first slides of a carousel) show different homes.
    internal static List<string> PortfolioPhotos(Org org, IReadOnlyList<Property> homes)
    {
        var photos = new List<string>();
        if (IsPublicUrl(org.HeroImageUrl)) photos.Add(org.HeroImageUrl!);
        var galleries = homes.Select(PropertyMedia).ToList();
        for (var round = 0; photos.Count < PortfolioPhotoMax && galleries.Any(g => g.Count > round); round++)
        {
            foreach (var gallery in galleries.Where(g => g.Count > round))
            {
                if (!photos.Contains(gallery[round])) photos.Add(gallery[round]);
                if (photos.Count == PortfolioPhotoMax) break;
            }
        }
        return photos;
    }

    // The facts the model may use: the home's place and the host's notes, a summary of the portfolio without any guest data, or only the
    // brand's name and tagline.
    private static string PromptOf(object request, MarketingSubject subject, StudioSettings settings)
    {
        var prompt = JsonSerializer.SerializeToNode(request, Json)!.AsObject();
        if (subject.Property is { } property)
        {
            prompt["city"] = property.City;
            prompt["country"] = property.Country;
            prompt["propertyNotes"] = settings.PropertyNotes.GetValueOrDefault(property.Id);
        }
        else if (subject.IsBrand)
        {
            prompt["brand"] = JsonSerializer.SerializeToNode(new { name = subject.Name, tagline = subject.Org?.Tagline }, Json);
        }
        else
        {
            prompt["portfolio"] = JsonSerializer.SerializeToNode(new
            {
                brand = subject.Name,
                tagline = subject.Org?.Tagline,
                homes = subject.Homes.Count,
                places = subject.Homes.Where(h => !string.IsNullOrWhiteSpace(h.City))
                    .GroupBy(h => (City: h.City.Trim(), h.Country))
                    .Select(g => new { city = g.Key.City, country = g.Key.Country, homes = g.Count() }).ToList(),
                highlights = subject.Homes.Take(PortfolioHighlights).Select(h => new
                {
                    name = h.Name,
                    city = h.City,
                    bedrooms = h.Bedrooms,
                    maxGuests = h.MaxGuests,
                    notes = settings.PropertyNotes.GetValueOrDefault(h.Id) is { } notes ? Truncate(notes, PortfolioNoteMax) : null,
                }).ToList(),
            }, Json);
        }
        return prompt.ToJsonString(Json);
    }

    private static string SubjectRules(MarketingSubject subject) => subject.IsBrand ? BrandRule : subject.IsPortfolio ? PortfolioRule : "";

    // Photos of the subject first, then the org's own images of the library: never an address the server did not store or check.
    private async Task<HashSet<string>> AllowedMediaAsync(HostScope scope, MarketingSubject subject, CancellationToken ct)
    {
        var allowed = subject.Photos.ToHashSet(StringComparer.Ordinal);
        if (!MediaLibraryEnabled) return allowed;
        var properties = db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope);
        var library = await db.MarketingMediaItems.AsNoTracking()
            .Where(m => m.OrgId == scope.OrgId && m.DeletedAt == null && (m.PropertyId == null || properties.Any(p => p.Id == m.PropertyId)))
            .Select(m => m.Url).ToListAsync(ct);
        allowed.UnionWith(library);
        return allowed;
    }

    // Credits follow the images, written by the server: on the cover and in the body of an e-mail, among the photos of a post.
    private async Task<MarketingCreative> WithCreditsAsync(Guid orgId, MarketingCreative creative, CancellationToken ct)
    {
        var urls = creative.Media.ToList();
        if (creative.Html is { } html) urls.AddRange(ImageSources(html));
        var credits = await MarketingMediaLibrary.CreditsAsync(db, orgId, urls.Distinct().ToList(), ct);
        return creative with { Credits = credits.Count == 0 ? null : credits };
    }

    private static IEnumerable<string> ImageSources(string html)
    {
        var parser = new AngleSharp.Html.Parser.HtmlParser();
        using var document = parser.ParseDocument(html);
        return document.QuerySelectorAll("img").Select(i => i.GetAttribute("src")).OfType<string>().ToList();
    }
}
