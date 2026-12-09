using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using System.Globalization;
using System.Text.Json;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/campaigns")]
[FeatureGate(FeatureFlags.CrmMarketing)]
[Authorize(Policy = CasazenPolicies.Marketing)]
public class CampaignsController(
    ICampaignService campaignService,
    AppDbContext db,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver) : ControllerBase
{
    private async Task<IQueryable<Campaign>> AccessibleAsync(Guid orgId)
    {
        var scope = await hostScopeResolver.ResolveHostScopeAsync(User, orgId, HttpContext.RequestAborted);
        var campaigns = db.Campaigns.Where(c => c.OrgId == orgId);
        if (scope == null) return campaigns.Where(c => false);
        if (scope.IsOrgWide) return campaigns;
        var properties = db.Properties.Where(p => p.OrgId == orgId).InScope(scope);
        return campaigns.Where(c => c.PropertyId.HasValue && properties.Any(p => p.Id == c.PropertyId));
    }

    [HttpGet("fields")]
    public IActionResult Fields() =>
        Ok(MarketingSegmentRules.FieldsFor(InsightsOn).Select(f => new { f.FieldId, fieldType = f.Type.ToString(), f.DisplayNameKey, f.Operators }));

    #region Segments

    [HttpPost("segments")]
    [ProducesResponseType(typeof(GuestSegmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<GuestSegmentDto>> CreateSegment([FromBody] CreateSegmentRequest request)
    {
        var (scope, refusal) = await ScopeAsync();
        if (scope is null) return refusal!;
        if (await RejectInvalidSegmentAsync(scope, request.Name, request.Condition) is { } invalid)
            return invalid;

        var segment = new GuestSegment
        {
            OrgId = scope.OrgId,
            Name = request.Name.Trim(),
            ConditionJson = JsonSerializer.Serialize(request.Condition),
            CreatedAt = DateTime.UtcNow
        };

        db.GuestSegments.Add(segment);
        await db.SaveChangesAsync(HttpContext.RequestAborted);

        return Ok((await DescribeAsync(scope, [segment]))[0]);
    }

    [HttpGet("segments")]
    [ProducesResponseType(typeof(List<GuestSegmentDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<GuestSegmentDto>>> GetSegments()
    {
        var (scope, refusal) = await ScopeAsync();
        if (scope is null) return refusal!;
        var ct = HttpContext.RequestAborted;
        // The system groups are written when they are read, so a new house or a change of the catalog shows at once. Kept rows whose key left
        // the catalog (a house no longer let) are hidden: a campaign still uses them, and deleting a group deletes its campaigns.
        var systemKeys = InsightsOn
            ? await HttpContext.RequestServices.GetRequiredService<MarketingSystemSegmentService>().EnsureAsync(scope.OrgId, ct)
            : null;
        var visible = (await GuestSegmentScope.VisibleAsync(db, scope, ct))
            .Where(s => s.SystemKey is null || systemKeys?.Contains(s.SystemKey) == true)
            .ToList();
        return Ok(await DescribeAsync(scope, visible));
    }

    [HttpGet("segments/{id:guid}")]
    [FeatureGate(FeatureFlags.MarketingAudienceInsights)]
    [ProducesResponseType(typeof(GuestSegmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<GuestSegmentDto>> GetSegment(Guid id)
    {
        var (scope, refusal) = await ScopeAsync();
        if (scope is null) return refusal!;
        var segment = await GuestSegmentScope.FindAsync(db, scope, id, HttpContext.RequestAborted);
        if (segment is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, "segment_not_found", "segment_not_found");
        return Ok((await DescribeAsync(scope, [segment]))[0]);
    }

    // A campaign not sent yet resolves its recipients at send time, so it follows the new rules; the host is told so
    // before saving (activeCampaignCount), and a sent campaign keeps its delivery records whatever the group becomes.
    [HttpPut("segments/{id:guid}")]
    [ProducesResponseType(typeof(GuestSegmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<GuestSegmentDto>> UpdateSegment(Guid id, [FromBody] CreateSegmentRequest request)
    {
        var (scope, refusal) = await ScopeAsync();
        if (scope is null) return refusal!;
        var segment = await GuestSegmentScope.FindAsync(db, scope, id, HttpContext.RequestAborted);
        if (segment is null)
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "segment_not_found", "segment_not_found");
        if (segment.SystemKey is not null)
            return this.ApiProblem(StatusCodes.Status409Conflict, "segment_system_readonly", "segment_system_readonly");
        if (!(await DescribeAsync(scope, [segment]))[0].CanEdit)
            return this.ApiProblem(StatusCodes.Status409Conflict, "segment_shared", "segment_shared");
        if (await RejectInvalidSegmentAsync(scope, request.Name, request.Condition) is { } invalid)
            return invalid;

        segment.Name = request.Name.Trim();
        segment.ConditionJson = JsonSerializer.Serialize(request.Condition);
        await db.SaveChangesAsync(HttpContext.RequestAborted);
        return Ok((await DescribeAsync(scope, [segment]))[0]);
    }

    // Deleting a group would delete the campaigns that use it (cascade) and break the e-mails and the newsletter that
    // point to it, so a group in use stays: its rules can still change. A post or an ad only used the group to be written.
    [HttpDelete("segments/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> DeleteSegment(Guid id)
    {
        var (scope, refusal) = await ScopeAsync();
        if (scope is null) return refusal!;
        var segment = await GuestSegmentScope.FindAsync(db, scope, id, HttpContext.RequestAborted);
        if (segment is null)
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "segment_not_found", "segment_not_found");
        if (segment.SystemKey is not null)
            return this.ApiProblem(StatusCodes.Status409Conflict, "segment_system_readonly", "segment_system_readonly");
        var usage = (await DescribeAsync(scope, [segment]))[0];
        if (!usage.CanEdit)
            return this.ApiProblem(StatusCodes.Status409Conflict, "segment_shared", "segment_shared");
        // The campaign count a collaborator sees leaves out the sent campaigns of the other properties, which the cascade would delete too.
        if (usage.ContentCount > 0 || usage.UsedByNewsletter ||
            await db.Campaigns.AnyAsync(c => c.OrgId == scope.OrgId && c.SegmentId == id, HttpContext.RequestAborted))
            return this.ApiProblem(StatusCodes.Status409Conflict, "segment_in_use", "segment_in_use");

        var posts = await db.MarketingAssets.Where(a => a.OrgId == scope.OrgId && a.SegmentId == id).ToListAsync(HttpContext.RequestAborted);
        posts.ForEach(a => a.SegmentId = null);
        db.GuestSegments.Remove(segment);
        await db.SaveChangesAsync(HttpContext.RequestAborted);
        return NoContent();
    }

    // A group has no property of its own. A collaborator who reaches only some properties counts only the campaigns and contents
    // they can open, and may change or delete a group only when nothing outside their properties depends on it: an unsent campaign
    // resolves its recipients from the rules at send time, and the newsletter and a campaign without a property are org-wide.
    private async Task<List<GuestSegmentDto>> DescribeAsync(HostScope scope, IReadOnlyList<GuestSegment> segments)
    {
        var ct = HttpContext.RequestAborted;
        var ids = segments.Select(s => s.Id).ToList();
        var campaigns = await db.Campaigns.Where(c => c.OrgId == scope.OrgId && ids.Contains(c.SegmentId))
            .Select(c => new { c.SegmentId, c.PropertyId, Sent = c.Status == CampaignStatus.Sent }).ToListAsync(ct);
        var contents = await db.MarketingAssets
            .Where(a => a.OrgId == scope.OrgId && a.SegmentId != null && ids.Contains(a.SegmentId.Value) && a.DismissedAt == null)
            .Where(a => a.Channel == MarketingChannels.Email || a.Channel == MarketingChannels.Newsletter)
            .Select(a => new { SegmentId = a.SegmentId!.Value, a.PropertyId, a.CampaignId }).ToListAsync(ct);
        var newsletterJson = await db.MarketingStudioSettings.Where(s => s.OrgId == scope.OrgId).Select(s => s.NewsletterJson).SingleOrDefaultAsync(ct);
        var newsletterSegment = NewsletterSegmentOf(newsletterJson);
        var reachable = scope.IsOrgWide ? null : await GuestSegmentScope.ReachablePropertiesAsync(db, scope, ct);
        bool Reaches(Guid? propertyId) => reachable is null || propertyId is { } id && reachable.Contains(id);
        var homeIds = segments.Select(s => MarketingSystemSegments.Find(s.SystemKey)?.PropertyId).OfType<Guid>().ToList();
        var homes = homeIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Properties.Where(p => p.OrgId == scope.OrgId && homeIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        var names = HttpContext.RequestServices.GetRequiredService<IMarketingSegmentNames>();
        var language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        // A system group is stored in the language of the org (campaigns, AI prompts and notifications read it); each caller reads it in theirs.
        string NameOf(GuestSegment segment) => MarketingSystemSegments.Find(segment.SystemKey) switch
        {
            null => segment.Name,
            { PropertyId: { } home } when !homes.ContainsKey(home) => segment.Name,
            var system => names.Name(system.Key, system.PropertyId is { } home ? homes[home] : null, language),
        };
        return segments.Select(s =>
        {
            var used = campaigns.Where(c => c.SegmentId == s.Id).ToList();
            var posts = contents.Where(a => a.SegmentId == s.Id).ToList();
            return new GuestSegmentDto
            {
                Id = s.Id,
                Name = NameOf(s),
                SystemKey = s.SystemKey,
                IsSystem = s.SystemKey is not null,
                Theme = MarketingSystemSegments.Find(s.SystemKey)?.Theme,
                Condition = GuestSegmentScope.ConditionOf(s),
                CreatedAt = s.CreatedAt,
                CampaignCount = used.Count(c => Reaches(c.PropertyId)),
                ActiveCampaignCount = used.Count(c => !c.Sent && Reaches(c.PropertyId)),
                ContentCount = posts.Count(a => a.CampaignId == null && Reaches(a.PropertyId)),
                UsedByNewsletter = newsletterSegment == s.Id,
                CanEdit = s.SystemKey is null &&
                    (reachable is null || (newsletterSegment != s.Id && used.All(c => c.Sent || Reaches(c.PropertyId)) && posts.All(a => Reaches(a.PropertyId)))),
            };
        }).ToList();
    }

    private static Guid? NewsletterSegmentOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<NewsletterPlan>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))?.SegmentId; }
        catch (JsonException) { return null; }
    }

    private async Task<ObjectResult?> RejectInvalidSegmentAsync(HostScope scope, string? name, Condition condition)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > GuestSegment.NameMaxLength)
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "segment_name_invalid", "marketing_segment_name_invalid", GuestSegment.NameMaxLength);
        if (RejectInvalidCondition(condition) is { } invalid)
            return invalid;
        return await GuestSegmentScope.ReachesAsync(db, scope, condition, HttpContext.RequestAborted)
            ? null
            : this.ApiProblem(StatusCodes.Status400BadRequest, "invalid_segment_rules", "marketing_invalid_condition");
    }

    // A caller without an organization has no session the API knows (401); one whose scope cannot be resolved is a
    // member who may not act here (403): the web app reads a 401 as an expired session and would ask to sign in again.
    private async Task<(HostScope? Scope, ActionResult? Refusal)> ScopeAsync()
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null) return (null, Unauthorized());
        var scope = await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, HttpContext.RequestAborted);
        return scope is null ? (null, Forbid()) : (scope, null);
    }

    [HttpGet("segments/{id}/preview")]
    [ProducesResponseType(typeof(SegmentPreviewDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SegmentPreviewDto>> PreviewSegment(Guid id, [FromQuery] Guid? propertyId = null)
    {
        var (scope, refusal) = await ScopeAsync();
        if (scope is null) return refusal!;

        if (InsightsOn)
        {
            var segment = await GuestSegmentScope.FindAsync(db, scope, id, HttpContext.RequestAborted)
                ?? throw new DomainRuleException("segment_not_found", "segment_not_found");
            var condition = GuestSegmentScope.ConditionOf(segment)
                ?? throw new DomainRuleException("invalid_condition_json", "marketing_invalid_condition");
            return Ok(await BreakdownAsync(condition, scope, propertyId));
        }

        var reach = await campaignService.PreviewReachAsync(id, scope, propertyId, HttpContext.RequestAborted);

        return Ok(new SegmentPreviewDto { Count = reach.Reachable, Eligible = reach.Eligible, Matching = reach.Matching });
    }

    [HttpPost("segments/preview")]
    [ProducesResponseType(typeof(SegmentPreviewDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<SegmentPreviewDto>> PreviewCondition([FromBody] SegmentPreviewRequest request)
    {
        var (scope, refusal) = await ScopeAsync();
        if (scope is null) return refusal!;

        if (RejectInvalidCondition(request.Condition) is { } invalid)
            return invalid;
        if (!await GuestSegmentScope.ReachesAsync(db, scope, request.Condition, HttpContext.RequestAborted))
            return this.ApiProblem(StatusCodes.Status400BadRequest, "invalid_segment_rules", "marketing_invalid_condition");

        if (InsightsOn)
            return Ok(await BreakdownAsync(request.Condition, scope, request.PropertyId));

        var reach = await campaignService.PreviewConditionReachAsync(request.Condition, scope, request.PropertyId, HttpContext.RequestAborted);

        return Ok(new SegmentPreviewDto { Count = reach.Reachable, Eligible = reach.Eligible, Matching = reach.Matching });
    }

    // The counts come from the breakdown itself, so the reasons always add up to the numbers shown next to them.
    private async Task<SegmentPreviewDto> BreakdownAsync(Condition condition, HostScope scope, Guid? propertyId)
    {
        var breakdown = await HttpContext.RequestServices.GetRequiredService<IMarketingAudienceBreakdown>()
            .BreakdownAsync(condition, scope, propertyId, HttpContext.RequestAborted);
        return new SegmentPreviewDto
        {
            Count = breakdown.Reachable,
            Eligible = breakdown.Eligible,
            Matching = Math.Max(breakdown.Matching, breakdown.Eligible),
            Reasons = breakdown.Reasons,
            ConsentCollectionActive = breakdown.ConsentCollectionActive,
        };
    }

    // The confirmation e-mail of the members who wait for it, asked at once: behind the flag of the bulk confirmations too (the legal review of
    // a request sent by the host to many addresses), and only for a caller who may write to the guests.
    [HttpPost("segments/{id:guid}/request-confirmations")]
    [FeatureGate(FeatureFlags.MarketingAudienceInsights)]
    [FeatureGate(FeatureFlags.MarketingImportConfirmation)]
    [Authorize(Policy = CasazenPolicies.GuestWrite)]
    [ProducesResponseType(typeof(GroupConfirmationsResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RequestConfirmations(Guid id)
    {
        var (scope, refusal) = await ScopeAsync();
        if (scope is null) return refusal!;
        var result = await HttpContext.RequestServices.GetRequiredService<MarketingGroupConfirmationService>()
            .RequestAsync(scope, id, HttpContext.RequestAborted);
        return Accepted(new GroupConfirmationsResponse(result.Queued, result.Remaining));
    }

    private bool InsightsOn =>
        HttpContext.RequestServices.GetRequiredService<IFeatureFlags>().IsEnabled(FeatureFlags.MarketingAudienceInsights);

    // The fields read from the stays and the contacts are refused while their flag is off, also in a group saved before it was turned off.
    private ObjectResult? RejectInvalidCondition(Condition condition) =>
        MarketingSegmentRules.IsValid(condition, HttpContext.RequestServices.GetRequiredService<IConditionEvaluator>())
        && (InsightsOn || !MarketingSegmentRules.UsesInsightFields(condition))
            ? null
            : this.ApiProblem(StatusCodes.Status400BadRequest, "invalid_segment_rules", "marketing_invalid_condition");

    #endregion

    #region Campaigns

    [HttpPost]
    [ProducesResponseType(typeof(CampaignDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<CampaignDto>> CreateCampaign([FromBody] CreateCampaignRequest request)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        var scope = await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, HttpContext.RequestAborted);
        if (scope == null || (!scope.IsOrgWide && request.PropertyId == null)) return Forbid();
        var studio = HttpContext.RequestServices.GetRequiredService<MarketingStudio>();
        var asText = string.Equals(request.BodyFormat, "text", StringComparison.OrdinalIgnoreCase);
        if (studio.CampaignViewerEnabled && (request.PropertyId is not null || studio.AllHomesEnabled))
        {
            var created = await studio.CreateStudioDraftAsync(scope, request.PropertyId, request.SegmentId, request.Subject,
                asText ? request.Body : null, asText ? null : request.Body, request.IsAiGenerated, User.GetUserId(), HttpContext.RequestAborted,
                request.SubjectKind);
            return Ok(MapToCampaignDto(created));
        }

        // Without the viewer a campaign has no content behind it to keep the subject: one of no home is only written in the studio.
        if (MarketingSubjectKinds.Normalize(request.SubjectKind) is not null)
        {
            var code = studio.AllHomesEnabled ? MarketingSubjectKinds.InvalidCode : "property_not_found";
            throw new DomainRuleException(code, code);
        }

        // The web app sends what the host typed as plain text: as HTML its line breaks would collapse into one paragraph in the mail client.
        var body = asText
            ? Casazen.Infrastructure.Marketing.MarketingEmailHtml.Paragraphs(request.Body)
            : await studio.SanitizeNewCampaignBodyAsync(scope, request.PropertyId, request.Body, HttpContext.RequestAborted);
        if (string.IsNullOrWhiteSpace(body))
            throw new DomainRuleException("marketing_brief_invalid", "marketing_brief_invalid");
        var campaign = request.PropertyId is { } propertyId
            ? await studio.CreatePropertyDraftAsync(scope, propertyId,
                request.SegmentId, request.Subject, body, request.IsAiGenerated, HttpContext.RequestAborted)
            : await campaignService.CreateDraftAsync(orgId.Value, request.SegmentId, request.Subject, body, request.IsAiGenerated,
                HttpContext.RequestAborted);

        return Ok(MapToCampaignDto(campaign));
    }

    [HttpGet]
    [ProducesResponseType(typeof(List<CampaignDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<CampaignDto>>> GetCampaigns()
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        var campaigns = await (await AccessibleAsync(orgId.Value))
            .Include(c => c.Segment)
            .Where(c => c.OrgId == orgId.Value)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync(HttpContext.RequestAborted);

        var dtos = campaigns.Select(MapToCampaignDto).ToList();
        var studio = HttpContext.RequestServices.GetRequiredService<MarketingStudio>();
        if (studio.CampaignViewerEnabled && dtos.Count > 0)
            dtos = await WithViewerFieldsAsync(studio, orgId.Value, dtos);

        return Ok(dtos);
    }

    // The rows of the campaign list show the property, the cover and why a send failed; the body stays for the clients that still read it.
    private async Task<List<CampaignDto>> WithViewerFieldsAsync(MarketingStudio studio, Guid orgId, List<CampaignDto> dtos)
    {
        var ct = HttpContext.RequestAborted;
        var scope = await hostScopeResolver.ResolveHostScopeAsync(User, orgId, ct);
        if (scope is null) return dtos;
        var ids = dtos.Select(d => d.Id).ToList();
        var propertyIds = dtos.Where(d => d.PropertyId != null).Select(d => d.PropertyId!.Value).Distinct().ToList();
        var names = await db.Properties.AsNoTracking().Where(p => p.OrgId == orgId && propertyIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Name }).ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        var assets = (await studio.Assets(scope).AsNoTracking()
                .Where(a => a.CampaignId != null && ids.Contains(a.CampaignId.Value) && a.ContentJson != null)
                .ToListAsync(ct))
            .GroupBy(a => a.CampaignId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(a => a.CreatedAt).First());
        var errors = await db.Campaigns.AsNoTracking().Where(c => c.OrgId == orgId && ids.Contains(c.Id) && c.LastError != null)
            .Select(c => new { c.Id, c.LastError }).ToDictionaryAsync(c => c.Id, c => c.LastError, ct);
        return dtos.Select(d => d with
        {
            PropertyName = d.PropertyId is { } p ? names.GetValueOrDefault(p) : null,
            AssetId = assets.TryGetValue(d.Id, out var asset) ? asset.Id : null,
            SubjectKind = asset?.SubjectKind,
            CoverUrl = asset is null ? null : MarketingStudio.CreativeOf(asset).Media.FirstOrDefault(),
            LastError = errors.GetValueOrDefault(d.Id),
        }).ToList();
    }

    [HttpGet("{id}")]
    [ProducesResponseType(typeof(CampaignDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CampaignDto>> GetCampaign(Guid id)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        var campaign = await (await AccessibleAsync(orgId.Value))
            .Include(c => c.Segment)
            .Where(c => c.Id == id && c.OrgId == orgId.Value)
            .FirstOrDefaultAsync(HttpContext.RequestAborted);

        if (campaign is null)
            return NotFound();

        return Ok(MapToCampaignDto(campaign));
    }

    [HttpPost("{id}/submit")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SubmitForApproval(Guid id)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        if (!await (await AccessibleAsync(orgId.Value)).AnyAsync(c => c.Id == id, HttpContext.RequestAborted)) return NotFound();
        await campaignService.SubmitForApprovalAsync(id, orgId.Value, HttpContext.RequestAborted);

        return NoContent();
    }

    [HttpPost("{id}/schedule")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ScheduleCampaign(Guid id, [FromBody] ScheduleCampaignRequest request)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        if (!await (await AccessibleAsync(orgId.Value)).AnyAsync(c => c.Id == id, HttpContext.RequestAborted)) return NotFound();
        await campaignService.ScheduleAsync(id, request.ScheduledAt, orgId.Value, HttpContext.RequestAborted);

        return NoContent();
    }

    [HttpGet("{id:guid}/detail")]
    [FeatureGate(FeatureFlags.MarketingCampaignViewer)]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [ProducesResponseType(typeof(CampaignDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<IActionResult> Detail(Guid id) =>
        WithViewerAsync(async (viewer, scope, ct) => Ok(await viewer.DetailAsync(scope, id, ct)));

    [HttpGet("{id:guid}/preview")]
    [FeatureGate(FeatureFlags.MarketingCampaignViewer)]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [ProducesResponseType(typeof(CampaignPreview), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<IActionResult> Preview(Guid id) =>
        WithViewerAsync(async (viewer, scope, ct) => Ok(await viewer.PreviewAsync(scope, id, ct)));

    [HttpPut("{id:guid}")]
    [FeatureGate(FeatureFlags.MarketingCampaignViewer)]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<IActionResult> UpdateText(Guid id, [FromBody] UpdateCampaignTextRequest request) =>
        WithAuthorAsync(async (viewer, scope, userId, ct) =>
            Ok(new { assetId = await viewer.UpdateTextAsync(scope, id, request.Subject, request.Body, userId, ct) }));

    [HttpDelete("{id:guid}")]
    [FeatureGate(FeatureFlags.MarketingCampaignViewer)]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Delete(Guid id) =>
        WithViewerAsync(async (viewer, scope, ct) =>
        {
            await viewer.DeleteAsync(scope, id, ct);
            return NoContent();
        });

    [HttpPost("{id:guid}/duplicate")]
    [FeatureGate(FeatureFlags.MarketingCampaignViewer)]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public Task<IActionResult> Duplicate(Guid id) =>
        WithAuthorAsync(async (viewer, scope, userId, ct) => Ok(new { id = await viewer.DuplicateAsync(scope, id, userId, ct) }));

    [HttpPost("{id:guid}/withdraw")]
    [FeatureGate(FeatureFlags.MarketingCampaignViewer)]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Withdraw(Guid id) =>
        WithAuthorAsync(async (viewer, scope, userId, ct) =>
        {
            var localizer = HttpContext.RequestServices.GetRequiredService<IStringLocalizer<SharedResources>>();
            await viewer.WithdrawAsync(scope, id, userId, localizer["campaign_withdrawn_reason"], ct);
            return NoContent();
        });

    [HttpPost("{id:guid}/approve")]
    [FeatureGate(FeatureFlags.MarketingCampaignViewer)]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Approve(Guid id) =>
        WithAuthorAsync(async (viewer, scope, userId, ct) =>
        {
            await viewer.ApproveAsync(scope, id, userId, ct);
            return NoContent();
        });

    [HttpPost("{id:guid}/return-to-draft")]
    [FeatureGate(FeatureFlags.MarketingCampaignViewer)]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<IActionResult> ReturnToDraft(Guid id) =>
        WithViewerAsync(async (viewer, scope, ct) =>
        {
            await viewer.ReturnToDraftAsync(scope, id, ct);
            return NoContent();
        });

    [HttpPost("{id:guid}/unschedule")]
    [FeatureGate(FeatureFlags.MarketingCampaignViewer)]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<IActionResult> Unschedule(Guid id) =>
        WithViewerAsync(async (viewer, scope, ct) =>
        {
            await viewer.UnscheduleAsync(scope, id, ct);
            return NoContent();
        });

    [HttpPut("{id:guid}/schedule")]
    [FeatureGate(FeatureFlags.MarketingCampaignViewer)]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public Task<IActionResult> Reschedule(Guid id, [FromBody] ScheduleCampaignRequest request) =>
        WithViewerAsync(async (viewer, scope, ct) =>
        {
            await viewer.ScheduleAsync(scope, id, request.ScheduledAt, ct);
            return NoContent();
        });

    [HttpPost("{id:guid}/send-now")]
    [FeatureGate(FeatureFlags.MarketingCampaignViewer)]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<IActionResult> SendNow(Guid id) =>
        WithViewerAsync(async (viewer, scope, ct) =>
        {
            await viewer.SendNowAsync(scope, id, ct);
            return NoContent();
        });

    [HttpPost("{id:guid}/test")]
    [FeatureGate(FeatureFlags.MarketingCampaignViewer)]
    [FeatureGate(FeatureFlags.MarketingContentStudio)]
    [EnableRateLimiting(RateLimitPolicies.CampaignTestSend)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public Task<IActionResult> SendTest(Guid id) =>
        WithAuthorAsync(async (viewer, scope, userId, ct) =>
        {
            // Only the caller's own address, verified by the identity provider: the test is never a way to write to someone else.
            var (address, verified) = await HttpContext.RequestServices.GetRequiredService<IAccountEmailResolver>().ResolveAsync(User, userId, ct);
            if (string.IsNullOrWhiteSpace(address) || !verified)
                throw new DomainRuleException("campaign_test_email_unverified", "campaign_test_email_unverified");
            await viewer.SendTestAsync(scope, id, address, ct);
            return Ok(new { sentTo = address });
        });

    private async Task<IActionResult> WithViewerAsync(Func<CampaignViewerService, HostScope, CancellationToken, Task<IActionResult>> action)
    {
        var ct = HttpContext.RequestAborted;
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(ct);
        if (orgId is null) return Unauthorized();
        var scope = await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, ct);
        if (scope is null) return NotFound();
        return await action(HttpContext.RequestServices.GetRequiredService<CampaignViewerService>(), scope, ct);
    }

    private Task<IActionResult> WithAuthorAsync(Func<CampaignViewerService, HostScope, string, CancellationToken, Task<IActionResult>> action) =>
        User.GetUserId() is { Length: > 0 } userId
            ? WithViewerAsync((viewer, scope, ct) => action(viewer, scope, userId, ct))
            : Task.FromResult<IActionResult>(Unauthorized());

    #endregion

    [HttpGet("{id:guid}/report")]
    [ProducesResponseType(typeof(CampaignReportDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Report(Guid id)
    {
        var ct = HttpContext.RequestAborted;
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(ct);
        if (!orgId.HasValue) return Unauthorized();
        var campaign = await (await AccessibleAsync(orgId.Value)).AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (campaign == null) return NotFound();
        var metrics = await db.CampaignDeliveries.Where(d => d.OrgId == orgId.Value && d.CampaignId == id)
            .GroupBy(d => d.CampaignId).Select(g => new
            {
                Bounced = g.Count(d => d.Bounced),
                Unsubscribed = g.Count(d => d.UnsubscribedAt != null)
            }).SingleOrDefaultAsync(ct);
        var assets = await db.MarketingAssets.AsNoTracking()
            .Where(a => a.OrgId == orgId.Value && a.CampaignId == id && a.Destination != null)
            .Select(a => new { a.Id, a.Clicks })
            .ToListAsync(ct);
        // The visits are the total of our own redirect, which knows no recipient; a body without the link would show a false 0.
        var linked = assets.Where(a => campaign.Body.Contains($"/api/marketing/visit/{a.Id:D}", StringComparison.OrdinalIgnoreCase)).ToList();
        var report = new CampaignReportDto(
            campaign.Id,
            campaign.Status,
            campaign.SentCount,
            campaign.ErrorCount,
            metrics?.Bounced ?? 0,
            metrics?.Unsubscribed ?? campaign.UnsubscribeCount,
            linked.Count == 0 ? null : linked.Sum(a => a.Clicks));
        if (HttpContext.RequestServices.GetRequiredService<MarketingStudio>().CampaignViewerEnabled &&
            await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, ct) is { } scope)
        {
            report = report with
            {
                Results = await HttpContext.RequestServices.GetRequiredService<CampaignViewerService>().ResultsAsync(scope, id, ct),
                AudienceSnapshot = CampaignViewerService.SnapshotOf(campaign),
            };
        }

        return Ok(report);
    }

    private CampaignDto MapToCampaignDto(Campaign campaign)
    {
        return new CampaignDto
        {
            Id = campaign.Id,
            PropertyId = campaign.PropertyId,
            SegmentId = campaign.SegmentId,
            SegmentName = campaign.Segment is { } segment
                ? MarketingSystemSegments.ReaderName(segment, HttpContext.RequestServices.GetService<IMarketingSegmentNames>(),
                    CultureInfo.CurrentUICulture.TwoLetterISOLanguageName)
                : null,
            Subject = campaign.Subject,
            Body = campaign.Body,
            IsAiGenerated = campaign.IsAiGenerated,
            Status = campaign.Status,
            ScheduledAt = campaign.ScheduledAt,
            SentAt = campaign.SentAt,
            SentCount = campaign.SentCount,
            ErrorCount = campaign.ErrorCount,
            UnsubscribeCount = campaign.UnsubscribeCount,
            CreatedAt = campaign.CreatedAt
        };
    }
}

#region DTOs

public record CreateSegmentRequest
{
    public required string Name { get; init; }
    public required Condition Condition { get; init; }
}

public record GuestSegmentDto
{
    public Guid Id { get; init; }
    public required string Name { get; init; }
    public Condition? Condition { get; init; }
    public DateTime CreatedAt { get; init; }
    public int CampaignCount { get; init; }
    public int ActiveCampaignCount { get; init; }
    public int ContentCount { get; init; }
    public bool UsedByNewsletter { get; init; }
    public bool CanEdit { get; init; }
    public string? SystemKey { get; init; }
    public bool IsSystem { get; init; }
    public string? Theme { get; init; }
}

public record SegmentPreviewRequest
{
    public required Condition Condition { get; init; }
    public Guid? PropertyId { get; init; }
}

public record SegmentPreviewDto
{
    public int Count { get; init; }
    public int Eligible { get; init; }
    public int Matching { get; init; }
    // Null while MarketingAudienceInsights is off: one count per CrmContactRules.AudienceReasons code, summing to the people the rules select.
    public IReadOnlyDictionary<string, int>? Reasons { get; init; }
    public bool? ConsentCollectionActive { get; init; }
}

public sealed record GroupConfirmationsResponse(int Queued, int Remaining);

public record CreateCampaignRequest
{
    public Guid? PropertyId { get; init; }
    public string? SubjectKind { get; init; }
    public Guid SegmentId { get; init; }
    public required string Subject { get; init; }
    public required string Body { get; init; }
    public bool IsAiGenerated { get; init; }
    // "text" = a body typed in a plain text box, whose line breaks must survive in the e-mail; anything else is HTML.
    public string? BodyFormat { get; init; }
}

public record CampaignDto
{
    public Guid? PropertyId { get; init; }
    public Guid Id { get; init; }
    public Guid SegmentId { get; init; }
    public string? SegmentName { get; init; }
    public required string Subject { get; init; }
    public required string Body { get; init; }
    public bool IsAiGenerated { get; init; }
    public CampaignStatus Status { get; init; }
    public DateTime? ScheduledAt { get; init; }
    public DateTime? SentAt { get; init; }
    public int SentCount { get; init; }
    public int ErrorCount { get; init; }
    public int UnsubscribeCount { get; init; }
    public DateTime CreatedAt { get; init; }
    public string? PropertyName { get; init; }
    public string? SubjectKind { get; init; }
    public Guid? AssetId { get; init; }
    public string? CoverUrl { get; init; }
    public string? LastError { get; init; }
}

public sealed record CampaignReportDto(
    Guid Id,
    CampaignStatus Status,
    int SentCount,
    int ErrorCount,
    int BouncedCount,
    int UnsubscribeCount,
    int? VisitCount)
{
    public CampaignResults? Results { get; init; }
    public CampaignAudienceSnapshot? AudienceSnapshot { get; init; }
}

public record ScheduleCampaignRequest
{
    public DateTime ScheduledAt { get; init; }
}

public record UpdateCampaignTextRequest
{
    public required string Subject { get; init; }
    public required string Body { get; init; }
}

#endregion
