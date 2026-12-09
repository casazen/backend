using System.Globalization;
using System.Net;
using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Marketing;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class MarketingStudio
{
    public bool CampaignViewerEnabled => ContentStudioEnabled && flags?.IsEnabled(FeatureFlags.MarketingCampaignViewer) == true;

    public bool AllHomesEnabled => flags?.IsEnabled(FeatureFlags.MarketingAllHomes) == true;

    // A content of all the homes leads to the org's own site, where the guest picks the home.
    private async Task SetDestinationAsync(MarketingAsset asset, StudioSettings settings, Property? property, CancellationToken ct)
    {
        if (property is null)
        {
            asset.ExternalDestination = false;
            asset.Destination = sites.TryLandingUrl(await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == asset.OrgId, ct));
            return;
        }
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
            ? html + $"<p><a href=\"{WebUtility.HtmlEncode(url)}\">{EmailTexts.Get(LinkKey(asset), culture)}</a></p>"
            : html;

    // A content of no home leads to the org's site like one of all the homes, but its label does not promise homes.
    private static string LinkKey(MarketingAsset asset) =>
        asset.SubjectKind == MarketingSubjectKinds.Brand ? "MarketingEmail_BrandLink"
        : asset.PropertyId is null ? "MarketingEmail_SiteLink" : "MarketingEmail_PropertyLink";

    private async Task<CultureInfo> OrgCultureAsync(Guid orgId, CancellationToken ct) =>
        GuestLanguages.CultureOf(await db.Orgs.AsNoTracking().Where(o => o.Id == orgId).Select(o => o.DefaultLanguage).SingleOrDefaultAsync(ct));

    // With the viewer on, every new e-mail is a studio content drawn in the layout when it is written: the body stored is the body approved
    // and the body sent, never restyled at the send.
    public async Task<Campaign> CreateStudioDraftAsync(HostScope scope, Guid? propertyId, Guid segmentId, string subject, string? text,
        string? html, bool aiGenerated, string? userId, CancellationToken ct, string? subjectKind = null)
    {
        var about = await SubjectAsync(scope, propertyId, subjectKind, ct);
        var property = about.Property;

        if (await GuestSegmentScope.FindAsync(db, scope, segmentId, ct) is null) throw Invalid("segment_not_found");
        var media = await AllowedMediaAsync(scope, about, ct);
        var clean = html is null ? null : MarketingEmailHtml.Sanitize(html, media.Contains) is { Length: > 0 } sanitized ? sanitized : null;
        var creative = await WithCreditsAsync(scope.OrgId,
            MarketingChannelRules.Normalize(new MarketingCreative(Body: (text ?? string.Empty).Trim(), Html: clean)), ct);
        subject = subject.Trim();
        if (MarketingChannelRules.Validate(MarketingChannels.Email, subject, creative, media.Contains) is { } error) throw Invalid(error);

        var asset = new MarketingAsset
        {
            OrgId = scope.OrgId,
            PropertyId = propertyId,
            SubjectKind = about.Kind,
            SegmentId = segmentId,
            Channel = MarketingChannels.Email,
            Subject = subject,
            Body = creative.Body,
        };
        await SetDestinationAsync(asset, await SettingsAsync(scope, ct), property, ct);

        var culture = await OrgCultureAsync(scope.OrgId, ct);
        if (TrackingUrl(asset) is not null) creative = creative with { CallToAction = LinkLabel(asset, creative, culture) };
        asset.ContentJson = JsonSerializer.Serialize(creative, Json);
        var body = await EmailBodyAsync(asset, creative, property?.Name ?? string.Empty, culture, ct);

        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        var campaign = await campaigns.CreateDraftAsync(scope.OrgId, segmentId, subject, body, aiGenerated, ct, propertyId);
        asset.CampaignId = campaign.Id;
        db.MarketingAssets.Add(asset);
        AddRevision(asset, RevisionSources.Manual, null, userId);
        await db.SaveChangesAsync(ct);
        if (transaction != null) await transaction.CommitAsync(ct);
        return campaign;
    }

    // A campaign written before the studio has no content behind it: its first edit makes one, so from then on it is edited in the studio
    // and drawn in the layout like the new ones.
    public async Task<Guid> AdoptCampaignAsync(HostScope scope, Campaign campaign, string subject, string text, string? userId, CancellationToken ct)
    {
        var asset = await Assets(scope).Where(a => a.CampaignId == campaign.Id).OrderBy(a => a.CreatedAt).FirstOrDefaultAsync(ct);
        if (asset?.ContentJson is not null) throw new DomainConflictException("campaign_edit_in_studio", "campaign_edit_in_studio");
        var creative = MarketingChannelRules.Normalize(new MarketingCreative(Body: text.Trim()));
        subject = subject.Trim();
        if (MarketingChannelRules.Validate(MarketingChannels.Email, subject, creative, _ => false) is { } error) throw Invalid(error);

        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (asset is null)
        {
            asset = new MarketingAsset
            {
                OrgId = scope.OrgId,
                PropertyId = campaign.PropertyId,
                SegmentId = campaign.SegmentId,
                Channel = MarketingChannels.Email,
                CampaignId = campaign.Id,
            };
            if (campaign.PropertyId is { } propertyId)
            {
                var property = await db.Properties.SingleAsync(p => p.Id == propertyId && p.OrgId == scope.OrgId, ct);
                await SetDestinationAsync(asset, await SettingsAsync(scope, ct), property, ct);
            }
            else
            {
                asset.Destination = sites.TryLandingUrl(await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == scope.OrgId, ct));
            }
            db.MarketingAssets.Add(asset);
        }

        var culture = await OrgCultureAsync(scope.OrgId, ct);
        if (TrackingUrl(asset) is not null) creative = creative with { CallToAction = LinkLabel(asset, creative, culture) };
        asset.Subject = subject;
        asset.Body = creative.Body;
        asset.ContentJson = JsonSerializer.Serialize(creative, Json);
        AddRevision(asset, RevisionSources.Manual, null, userId);
        campaign.Subject = subject;
        campaign.Body = await EmailBodyAsync(asset, creative, string.Empty, culture, ct);
        await db.SaveChangesAsync(ct);
        if (transaction != null) await transaction.CommitAsync(ct);
        return asset.Id;
    }

    // The copy is a new draft with its own content, so its link counts its own visits and bookings, not the original's.
    public async Task<Guid> DuplicateCampaignAsync(HostScope scope, Campaign source, string? userId, CancellationToken ct)
    {
        var original = await Assets(scope).AsNoTracking().Where(a => a.CampaignId == source.Id)
            .OrderByDescending(a => a.ContentJson != null).ThenBy(a => a.CreatedAt).FirstOrDefaultAsync(ct);
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        var subject = source.Subject;
        var body = source.Body;
        MarketingAsset? copy = null;
        if (original is not null)
        {
            copy = new MarketingAsset
            {
                OrgId = scope.OrgId,
                PropertyId = original.PropertyId,
                SubjectKind = original.SubjectKind,
                SegmentId = source.SegmentId,
                Channel = original.Channel,
                Subject = original.Subject,
                Body = original.Body,
                ContentJson = original.ContentJson,
                Destination = original.Destination,
                ExternalDestination = original.ExternalDestination,
                TemplateKey = original.TemplateKey,
            };
            if (EditedAfterApproval(source, original))
            {
                subject = original.Subject;
                body = await EmailBodyAsync(copy, CreativeOf(original), (await SubjectOfAsync(original, ct)).Name, await OrgCultureAsync(scope.OrgId, ct), ct);
            }
            else
            {
                body = body.Replace($"/api/marketing/visit/{original.Id:D}", $"/api/marketing/visit/{copy.Id:D}", StringComparison.OrdinalIgnoreCase);
            }
        }

        var campaign = await campaigns.CreateDraftAsync(scope.OrgId, source.SegmentId, subject, body, source.IsAiGenerated, ct, source.PropertyId);
        if (copy is not null)
        {
            copy.CampaignId = campaign.Id;
            db.MarketingAssets.Add(copy);
            AddRevision(copy, RevisionSources.Manual, null, userId);
            await db.SaveChangesAsync(ct);
        }

        if (transaction != null) await transaction.CommitAsync(ct);
        return campaign.Id;
    }

    // A campaign that is sending or was sent keeps the words it went out with, while its content may be edited later: the copy takes the newer words.
    private static bool EditedAfterApproval(Campaign source, MarketingAsset original) =>
        source.Status is CampaignStatus.Sending or CampaignStatus.Sent or CampaignStatus.Failed &&
        original.ContentJson is not null && MarketingChannels.IsEmail(original.Channel) &&
        original.UpdatedAt > (source.ApprovedAt ?? source.SubmittedAt ?? source.CreatedAt);

    // The label of the link is in the language of the words, which the server cannot otherwise know; a generic campaign points to the
    // homes of the org, not to one property.
    private static string LinkLabel(MarketingAsset asset, MarketingCreative creative, CultureInfo fallback) =>
        EmailTexts.Get(LinkKey(asset),
            GuestLanguages.CultureOf(MarketingContentLanguage.Detect($"{creative.Headline} {creative.Body} {creative.Html}", fallback.TwoLetterISOLanguageName)));

    private async Task<string> EmailBodyAsync(MarketingAsset asset, MarketingCreative creative, string propertyName, CultureInfo culture, CancellationToken ct)
    {
        if (!CampaignViewerEnabled) return EmailBodyOf(asset, creative, propertyName, culture);
        var link = TrackingUrl(asset);
        if (creative.CallToAction.Length == 0 && link is not null) creative = creative with { CallToAction = LinkLabel(asset, creative, culture) };
        return MarketingEmailHtml.Render(creative, await MarketingEmailLayouts.ForAsync(db, asset.OrgId, asset.PropertyId, ct), link);
    }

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
        var culture = await OrgCultureAsync(scope.OrgId, ct);
        if (CampaignViewerEnabled)
        {
            // The words change, the rest of the content (title, photo, button) stays: the approver edits the text, not the layout.
            var creative = (asset is { ContentJson: not null } ? CreativeOf(asset) : new MarketingCreative()) with { Body = text.Trim(), Html = null };
            if (asset is not null) return await EmailBodyAsync(asset, creative, string.Empty, culture, ct);
            var propertyId = await db.Campaigns.AsNoTracking().Where(c => c.Id == campaignId && c.OrgId == scope.OrgId)
                .Select(c => c.PropertyId).SingleOrDefaultAsync(ct);
            return MarketingEmailHtml.Render(creative, await MarketingEmailLayouts.ForAsync(db, scope.OrgId, propertyId, ct), null);
        }

        return asset is null ? html : WithPropertyLink(asset, html, culture);
    }

    public async Task<string> SanitizeCampaignBodyAsync(HostScope scope, Guid campaignId, string html, CancellationToken ct)
    {
        var propertyId = await db.Campaigns.AsNoTracking().Where(c => c.Id == campaignId && c.OrgId == scope.OrgId)
            .Select(c => c.PropertyId).SingleOrDefaultAsync(ct);
        var kind = await Assets(scope).AsNoTracking().Where(a => a.CampaignId == campaignId).OrderBy(a => a.CreatedAt)
            .Select(a => a.SubjectKind).FirstOrDefaultAsync(ct);
        return await SanitizeNewCampaignBodyAsync(scope, propertyId, html, ct, kind);
    }

    // HTML written by a person or sent straight to the API is cleaned like the studio's: only the photos of the homes and the org's own
    // images, so a mass e-mail never carries an image that tells a third party who opened it, and only https or mailto links. A campaign of
    // the whole organization keeps the photos of every home; one of no home only the org's own images.
    public async Task<string> SanitizeNewCampaignBodyAsync(HostScope scope, Guid? propertyId, string html, CancellationToken ct, string? subjectKind = null)
    {
        var property = propertyId is { } id
            ? await db.Properties.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id && p.OrgId == scope.OrgId, ct)
            : null;
        var orgWide = propertyId is null && scope.IsOrgWide && AllHomesEnabled;
        MarketingSubject? subject = property is not null ? OfProperty(property)
            : !orgWide ? null
            : MarketingSubjectKinds.Normalize(subjectKind) == MarketingSubjectKinds.Brand ? await BrandAsync(scope.OrgId, ct)
            : await PortfolioAsync(scope.OrgId, ct);
        HashSet<string> photos = subject is null ? [] : await AllowedMediaAsync(scope, subject, ct);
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
