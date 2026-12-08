using System.Globalization;
using System.Net;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Marketing;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class MarketingStudio
{
    private async Task SetDestinationAsync(MarketingAsset asset, StudioSettings settings, Property property, CancellationToken ct)
    {
        var external = settings.PropertyUrls.GetValueOrDefault(property.Id);
        asset.ExternalDestination = external != null;
        if (external != null)
        {
            asset.Destination = external;
            return;
        }
        var org = await db.Orgs.SingleAsync(o => o.Id == asset.OrgId, ct);
        asset.Destination = sites.TryPropertyUrl(org, property.Slug ?? property.Id.ToString());
    }

    // The body is written once for every recipient, in the host's language, so the label follows the account language, not the reader's.
    private string WithPropertyLink(MarketingAsset asset, string html, CultureInfo culture) =>
        TrackingUrl(asset) is { } url
            ? html + $"<p><a href=\"{WebUtility.HtmlEncode(url)}\">{EmailTexts.Get("MarketingEmail_PropertyLink", culture)}</a></p>"
            : html;

    private async Task<CultureInfo> OrgCultureAsync(Guid orgId, CancellationToken ct) =>
        GuestLanguages.CultureOf(await db.Orgs.AsNoTracking().Where(o => o.Id == orgId).Select(o => o.DefaultLanguage).SingleOrDefaultAsync(ct));

    public async Task<Campaign> CreatePropertyDraftAsync(HostScope scope, Guid propertyId, Guid segmentId, string subject,
        string html, bool aiGenerated, CancellationToken ct)
    {
        var property = await db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope).SingleOrDefaultAsync(p => p.Id == propertyId, ct)
            ?? throw Invalid("property_not_found");
        if (await GuestSegmentScope.FindAsync(db, scope, segmentId, ct) is null) throw Invalid("segment_not_found");
        var asset = new MarketingAsset
        {
            OrgId = scope.OrgId,
            PropertyId = propertyId,
            SegmentId = segmentId,
            Channel = "email",
            Subject = subject,
            Body = html
        };
        await SetDestinationAsync(asset, await SettingsAsync(scope, ct), property, ct);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        var culture = await OrgCultureAsync(scope.OrgId, ct);
        var campaign = await campaigns.CreateDraftAsync(scope.OrgId, segmentId, subject, WithPropertyLink(asset, html, culture), aiGenerated, ct, propertyId);
        asset.CampaignId = campaign.Id;
        db.MarketingAssets.Add(asset);
        await db.SaveChangesAsync(ct);
        if (transaction != null) await transaction.CommitAsync(ct);
        return campaign;
    }

    // The same builder as the creation, with the same content: the link to the property keeps its address and appears once.
    public async Task<string> CampaignBodyFromTextAsync(HostScope scope, Guid campaignId, string text, CancellationToken ct)
    {
        var html = MarketingEmailHtml.Paragraphs(text);
        var asset = await Assets(scope).AsNoTracking().Where(a => a.CampaignId == campaignId).OrderBy(a => a.CreatedAt).FirstOrDefaultAsync(ct);
        return asset is null ? html : WithPropertyLink(asset, html, await OrgCultureAsync(scope.OrgId, ct));
    }

    public async Task<string> SanitizeCampaignBodyAsync(HostScope scope, Guid campaignId, string html, CancellationToken ct)
    {
        var propertyId = await db.Campaigns.AsNoTracking().Where(c => c.Id == campaignId && c.OrgId == scope.OrgId)
            .Select(c => c.PropertyId).SingleOrDefaultAsync(ct);
        return await SanitizeNewCampaignBodyAsync(scope, propertyId, html, ct);
    }

    // HTML written by a person or sent straight to the API is cleaned like the studio's: only the property's own photos, so a mass e-mail
    // never carries an image that tells a third party who opened it, and only https or mailto links. A campaign of the whole organization
    // has no property, so it keeps no image.
    public async Task<string> SanitizeNewCampaignBodyAsync(HostScope scope, Guid? propertyId, string html, CancellationToken ct)
    {
        var property = propertyId is { } id
            ? await db.Properties.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id && p.OrgId == scope.OrgId, ct)
            : null;
        List<string> photos = property is null ? [] : PropertyMedia(property);
        return MarketingEmailHtml.Sanitize(html, photos.Contains);
    }

    // Only contents with a studio layout open in the studio: a manual draft keeps its HTML as the body, which the studio would show as text.
    public async Task<Dictionary<Guid, Guid>> StudioAssetsOfCampaignsAsync(HostScope scope, IReadOnlyCollection<Guid> campaignIds, CancellationToken ct)
    {
        if (!ContentStudioEnabled || campaignIds.Count == 0) return [];
        var rows = await Assets(scope).AsNoTracking()
            .Where(a => a.CampaignId != null && campaignIds.Contains(a.CampaignId.Value) && a.ContentJson != null)
            .Select(a => new { CampaignId = a.CampaignId!.Value, a.Id, a.CreatedAt })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.CampaignId).ToDictionary(g => g.Key, g => g.OrderBy(r => r.CreatedAt).First().Id);
    }
}
