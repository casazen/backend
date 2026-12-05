using System.Globalization;
using System.Net;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Email.Templates;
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
}
