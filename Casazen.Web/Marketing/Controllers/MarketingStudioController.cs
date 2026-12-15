using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/campaigns/studio")]
[FeatureGate(FeatureFlags.CrmMarketing)]
[Authorize(Policy = CasazenPolicies.Marketing)]
public sealed class MarketingStudioController(MarketingStudio studio, AppDbContext db, IOrgContextResolver orgs,
    IHostScopeResolver scopes, TimeProvider clock) : ControllerBase
{
    private async Task<IActionResult> WithinScope(Func<HostScope, Task<IActionResult>> action)
    {
        var ct = HttpContext.RequestAborted;
        var org = await orgs.GetOrProvisionOrgIdAsync(ct);
        if (org is null) return Unauthorized();
        if (HttpContext.Features.Get<CommercialEntitlements>()?.Modules.Contains("crm") == false)
            studio.LimitToDirectPublishing();
        var scope = await scopes.ResolveHostScopeAsync(User, org.Value, ct);
        return scope is null ? Forbid() : await action(scope);
    }

    // A version of a content names its author, and the edit of a campaign waiting for approval is recorded in the queue under that name.
    private Task<IActionResult> AsAuthor(Func<string, Task<IActionResult>> action) =>
        User.GetUserId() is { Length: > 0 } userId
            ? action(userId)
            : Task.FromResult<IActionResult>(this.ApiProblem(StatusCodes.Status401Unauthorized, ProblemCodes.Unauthorized, "UserIdMissing"));

    [HttpGet("settings")]
    public Task<IActionResult> GetSettings(CancellationToken ct) =>
        WithinScope(async scope => Ok(await studio.SettingsAsync(scope, ct)));

    [HttpGet("sender")]
    public Task<IActionResult> Sender(CancellationToken ct) =>
        WithinScope(async scope => Ok(await studio.SenderAsync(scope, ct)));

    [HttpPut("settings")]
    public Task<IActionResult> SaveSettings(StudioSettings settings, CancellationToken ct) =>
        WithinScope(async scope =>
        {
            if (!scope.IsOrgWide) return Forbid();
            await studio.SaveSettingsAsync(scope, settings, ct);
            return Ok(await studio.SettingsAsync(scope, ct));
        });

    [HttpPost("events")]
    [AiRateLimit]
    public Task<IActionResult> Events(EventRequest request, CancellationToken ct) =>
        WithinScope(async scope => Ok(await studio.EventsAsync(scope, request, ct)));

    [HttpPost("social")]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [FeatureGate(FeatureFlags.MarketingSocialPublishing)]
    public Task<IActionResult> CreateSocialPost(SocialPostDraft draft, CancellationToken ct) =>
        AsAuthor(userId => WithinScope(async scope => Ok(ViewAsset(await studio.CreateSocialPostAsync(scope, draft, userId, ct)))));

    [HttpPost("generate")]
    [AiRateLimit]
    public Task<IActionResult> Generate(StudioBrief brief, CancellationToken ct) =>
        WithinScope(async scope => Ok(ViewAsset(await studio.GenerateAsync(scope, brief, ct))));

    public record VoiceExamples(string? Examples, string? Website);
    public record SegmentBrief(string Brief, SegmentSuggestion? Current = null);

    [HttpPost("suggest-voice")]
    [AiRateLimit]
    public Task<IActionResult> SuggestVoice(VoiceExamples request, CancellationToken ct) =>
        WithinScope(async scope => Ok(new { voice = await studio.SuggestVoiceAsync(scope, request.Examples, request.Website, ct) }));

    [HttpPost("suggest-segment")]
    [AiRateLimit]
    public Task<IActionResult> SuggestSegment(SegmentBrief request, CancellationToken ct) =>
        WithinScope(async scope => Ok(await studio.SuggestSegmentAsync(scope, request.Brief, ct, request.Current)));

    [HttpGet("assets")]
    public Task<IActionResult> Assets([FromServices] IFeatureFlags flags, CancellationToken ct) => WithinScope(async scope =>
    {
        var rows = await studio.Assets(scope).AsNoTracking().OrderByDescending(a => a.CreatedAt).Take(200).ToListAsync(ct);
        var latest = flags.IsEnabled(FeatureFlags.MarketingSocialHub)
            ? await MarketingSocialService.LatestPostsAsync(db, scope.OrgId, rows.Where(a => MarketingChannels.IsSocial(a.Channel)).Select(a => a.Id).ToList(), ct)
            : null;
        return Ok(rows.Select(a => ViewAsset(a, latest?.GetValueOrDefault(a.Id))));
    });

    // A content older than the newest 200 of the list is still opened by its own link, in the same reach as the list.
    [HttpGet("assets/{id:guid}")]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    public Task<IActionResult> Asset(Guid id, CancellationToken ct) => WithinScope(async scope =>
    {
        var asset = await studio.Assets(scope).AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);
        return asset is null ? NotFound() : Ok(ViewAsset(asset));
    });

    [HttpPost("assets/{id:guid}/dismiss")]
    public Task<IActionResult> Dismiss(Guid id, CancellationToken ct) => WithinScope(async scope =>
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var updated = await studio.Assets(scope).Where(a => a.Id == id && a.ApprovedAt == null && a.CampaignId == null)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.DismissedAt, now), ct);
        return updated == 0 ? NotFound() : NoContent();
    });

    [HttpPost("assets/{id:guid}/approve")]
    public Task<IActionResult> Approve(Guid id, CancellationToken ct) => WithinScope(async scope =>
    {
        var query = studio.Assets(scope).Where(a => a.Id == id);
        var now = clock.GetUtcNow().UtcDateTime;
        await query.Where(a => a.Channel != "email" && a.Channel != "newsletter" && a.ApprovedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.ApprovedAt, now), ct);
        var asset = await query.AsNoTracking().SingleOrDefaultAsync(ct);
        if (asset == null) return NotFound();
        if (asset.ApprovedAt == null) return Conflict();
        return Ok(ViewAsset(asset));
    });

    [HttpPost("assets/{id:guid}/draft")]
    public Task<IActionResult> Draft(Guid id, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] StudioEdit? edit, CancellationToken ct) =>
        WithinScope(async scope => Ok(new { id = await studio.DraftAsync(scope, id, edit, ct, User.GetUserId()) }));

    [HttpGet("assets/{id:guid}/results")]
    public Task<IActionResult> Results(Guid id, CancellationToken ct) => WithinScope(async scope =>
    {
        var asset = await studio.Assets(scope).AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);
        if (asset == null) return NotFound();
        var key = asset.Id.ToString("D");
        var revenue = await db.Bookings.Where(b => !asset.ExternalDestination && b.OrgId == scope.OrgId && (asset.PropertyId == null || b.PropertyId == asset.PropertyId) &&
            b.AttributionCampaign == key && (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn || b.Status == BookingStatus.CheckedOut))
            .GroupBy(b => b.Property.Currency).Select(g => new { currency = g.Key, revenue = g.Sum(b => b.TotalPrice), count = g.Count() }).ToListAsync(ct);
        return Ok(new { asset.Clicks, bookings = revenue.Sum(g => g.count), revenueByCurrency = revenue, asset.ExternalDestination });
    });

    [HttpGet("media")]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    public Task<IActionResult> Media([FromQuery] Guid? propertyId, [FromQuery] string? subjectKind, CancellationToken ct) =>
        WithinScope(async scope => Ok(await studio.MediaAsync(scope, propertyId, ct, subjectKind)));

    [HttpPut("assets/{id:guid}/content")]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    public Task<IActionResult> UpdateContent(Guid id, ContentEdit edit, CancellationToken ct) =>
        AsAuthor(userId => WithinScope(async scope => Ok(ViewAsset(await studio.UpdateContentAsync(scope, id, edit, userId, ct)))));

    [HttpPost("assets/{id:guid}/refine")]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [AiRateLimit]
    public Task<IActionResult> Refine(Guid id, RefineRequest request, CancellationToken ct) =>
        AsAuthor(userId => WithinScope(async scope => Ok(ViewAsset(await studio.RefineAsync(scope, id, request, userId, ct)))));

    [HttpGet("assets/{id:guid}/revisions")]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    public Task<IActionResult> Revisions(Guid id, CancellationToken ct) =>
        WithinScope(async scope => Ok(await studio.RevisionsAsync(scope, id, ct)));

    [HttpPost("assets/{id:guid}/revisions/{number:int}/restore")]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    public Task<IActionResult> Restore(Guid id, int number, CancellationToken ct) =>
        AsAuthor(userId => WithinScope(async scope => Ok(ViewAsset(await studio.RestoreAsync(scope, id, number, userId, ct)))));

    [HttpPost("assets/{id:guid}/email-preview")]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    public Task<IActionResult> EmailPreview(Guid id,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] PreviewRequest? request, CancellationToken ct) =>
        WithinScope(async scope => Ok(await studio.EmailPreviewAsync(scope, id, request, ct)));

    private object ViewAsset(MarketingAsset a) => ViewAsset(a, null);

    private object ViewAsset(MarketingAsset a, LatestSocialPost? latestPost) => new
    {
        a.Id,
        a.PropertyId,
        a.SubjectKind,
        a.SegmentId,
        a.CampaignId,
        a.Channel,
        a.Subject,
        a.Body,
        a.Keywords,
        a.Audience,
        a.Budget,
        a.ApprovedAt,
        a.CreatedAt,
        a.UpdatedAt,
        a.Revision,
        content = a.ContentJson == null ? null : MarketingStudio.CreativeOf(a),
        sourceEvent = a.SourceEventJson == null ? null : System.Text.Json.JsonSerializer.Deserialize<LocalEvent>(a.SourceEventJson, System.Text.Json.JsonSerializerOptions.Web),
        trackingUrl = studio.TrackingUrl(a),
        // What a guest may see: the public page with its utm tags, never the address of the API that counts the click.
        publicUrl = MarketingStudio.IsPublicUrl(a.Destination) ? MarketingStudio.TaggedDestination(a) : null,
        latestPost,
    };
}

[ApiController]
[Route("api/marketing/visit")]
public sealed class MarketingVisitController(AppDbContext db, MarketingVisitCountLimiter counter) : ControllerBase
{
    [HttpGet("{id:guid}")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicMarketingVisit)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Visit(Guid id, CancellationToken ct)
    {
        var query = MarketingVisits.Countable(db, id);
        var asset = await query.AsNoTracking().SingleOrDefaultAsync(ct);
        if (asset == null || !MarketingStudio.IsPublicUrl(asset.Destination)) return NotFound();
        // A preview, a scanner or a repeat from the same client still gets the link: only the counter skips it.
        await MarketingVisits.CountAsync(db, counter, HttpContext, query, asset.Id, ct);
        return Redirect(MarketingStudio.TaggedDestination(asset));
    }
}
