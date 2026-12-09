using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Marketing;

// FooterHtml is markup the server built (the sender block and the unsubscribe links), never text of the host or of the AI: it is drawn as it is.
public sealed record MarketingEmailLayout(string BrandName, string? Eyebrow, string AccentColor, string? FooterHtml);

public static class MarketingEmailLayouts
{
    public const string DefaultAccent = "#0f766e";

    // The button draws white text on the accent: a brand colour that would not read (WCAG AA for normal text) is replaced, not darkened, so
    // the host's colour is never shown changed.
    public const double MinContrastWithWhite = 4.5;

    public static string AccentOf(string? color) =>
        GuestEmailBranding.CleanColor(color) is { } clean && ShowcaseColor.ContrastWithWhite(clean) >= MinContrastWithWhite ? clean : DefaultAccent;

    public static MarketingEmailLayout For(Org org, Property? property, string? footerHtml = null)
    {
        ArgumentNullException.ThrowIfNull(org);
        var displayName = GuestEmailBranding.CleanName(org.DisplayName);
        var brand = displayName ?? GuestEmailBranding.CleanName(org.Name) ?? string.Empty;
        var eyebrow = property is null ? displayName ?? NullIfEmpty(brand) : GuestEmailBranding.CleanName(property.Name);
        return new MarketingEmailLayout(brand, eyebrow, AccentOf(org.ThemeColor), footerHtml);
    }

    public static async Task<MarketingEmailLayout> ForAsync(AppDbContext db, Guid orgId, Guid? propertyId, CancellationToken ct, string? footerHtml = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        var org = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == orgId, ct);
        Property? property = null;
        if (propertyId is { } id)
        {
            property = await db.Properties.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id && p.OrgId == orgId, ct)
                ?? throw new DomainRuleException("property_not_found", "property_not_found");
        }
        return For(org, property, footerHtml);
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
}
