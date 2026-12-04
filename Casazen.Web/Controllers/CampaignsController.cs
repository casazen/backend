using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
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
    public IActionResult Fields() => Ok(MarketingSegmentRules.Fields.Select(f => new { f.FieldId, fieldType = f.Type.ToString(), f.DisplayNameKey, f.Operators }));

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

        return Ok((await DescribeAsync(scope.OrgId, [segment]))[0]);
    }

    [HttpGet("segments")]
    [ProducesResponseType(typeof(List<GuestSegmentDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<GuestSegmentDto>>> GetSegments()
    {
        var (scope, refusal) = await ScopeAsync();
        if (scope is null) return refusal!;
        return Ok(await DescribeAsync(scope.OrgId, await GuestSegmentScope.VisibleAsync(db, scope, HttpContext.RequestAborted)));
    }

    // A campaign not sent yet resolves its recipients at send time, so it follows the new rules; the host is told so
    // before saving (activeCampaignCount), and a sent campaign keeps its delivery records whatever the group becomes.
    [HttpPut("segments/{id:guid}")]
    [ProducesResponseType(typeof(GuestSegmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<GuestSegmentDto>> UpdateSegment(Guid id, [FromBody] CreateSegmentRequest request)
    {
        var (scope, refusal) = await ScopeAsync();
        if (scope is null) return refusal!;
        var segment = await GuestSegmentScope.FindAsync(db, scope, id, HttpContext.RequestAborted);
        if (segment is null)
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "segment_not_found", "segment_not_found");
        if (await RejectInvalidSegmentAsync(scope, request.Name, request.Condition) is { } invalid)
            return invalid;

        segment.Name = request.Name.Trim();
        segment.ConditionJson = JsonSerializer.Serialize(request.Condition);
        await db.SaveChangesAsync(HttpContext.RequestAborted);
        return Ok((await DescribeAsync(scope.OrgId, [segment]))[0]);
    }

    // Deleting a group would delete the campaigns that use it (cascade) and break the contents and the newsletter that
    // point to it, so a group in use stays: its rules can still change.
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
        var usage = (await DescribeAsync(scope.OrgId, [segment]))[0];
        if (usage.CampaignCount > 0 || usage.ContentCount > 0 || usage.UsedByNewsletter)
            return this.ApiProblem(StatusCodes.Status409Conflict, "segment_in_use", "segment_in_use");

        db.GuestSegments.Remove(segment);
        await db.SaveChangesAsync(HttpContext.RequestAborted);
        return NoContent();
    }

    private async Task<List<GuestSegmentDto>> DescribeAsync(Guid orgId, IReadOnlyList<GuestSegment> segments)
    {
        var ids = segments.Select(s => s.Id).ToList();
        var campaigns = await db.Campaigns.Where(c => c.OrgId == orgId && ids.Contains(c.SegmentId))
            .GroupBy(c => c.SegmentId)
            .Select(g => new { SegmentId = g.Key, All = g.Count(), Active = g.Count(c => c.Status != CampaignStatus.Sent) })
            .ToDictionaryAsync(g => g.SegmentId, HttpContext.RequestAborted);
        var contents = await db.MarketingAssets
            .Where(a => a.OrgId == orgId && a.SegmentId != null && ids.Contains(a.SegmentId.Value) && a.DismissedAt == null && a.CampaignId == null)
            .GroupBy(a => a.SegmentId!.Value).Select(g => new { SegmentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.SegmentId, g => g.Count, HttpContext.RequestAborted);
        var newsletterJson = await db.MarketingStudioSettings.Where(s => s.OrgId == orgId).Select(s => s.NewsletterJson).SingleOrDefaultAsync(HttpContext.RequestAborted);
        var newsletterSegment = NewsletterSegmentOf(newsletterJson);
        return segments.Select(s => new GuestSegmentDto
        {
            Id = s.Id,
            Name = s.Name,
            Condition = GuestSegmentScope.ConditionOf(s),
            CreatedAt = s.CreatedAt,
            CampaignCount = campaigns.GetValueOrDefault(s.Id)?.All ?? 0,
            ActiveCampaignCount = campaigns.GetValueOrDefault(s.Id)?.Active ?? 0,
            ContentCount = contents.GetValueOrDefault(s.Id),
            UsedByNewsletter = newsletterSegment == s.Id,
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

        var reach = await campaignService.PreviewReachAsync(id, scope, propertyId, HttpContext.RequestAborted);

        return Ok(new SegmentPreviewDto { Count = reach.Reachable, Matching = reach.Matching });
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

        var reach = await campaignService.PreviewConditionReachAsync(request.Condition, scope, request.PropertyId, HttpContext.RequestAborted);

        return Ok(new SegmentPreviewDto { Count = reach.Reachable, Matching = reach.Matching });
    }

    private ObjectResult? RejectInvalidCondition(Condition condition) =>
        MarketingSegmentRules.IsValid(condition, HttpContext.RequestServices.GetRequiredService<IConditionEvaluator>())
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
        // The web app sends what the host typed as plain text: as HTML its line breaks would collapse into one paragraph in the mail client.
        var body = string.Equals(request.BodyFormat, "text", StringComparison.OrdinalIgnoreCase)
            ? Casazen.Infrastructure.Marketing.MarketingEmailHtml.Paragraphs(request.Body)
            : request.Body;
        var campaign = request.PropertyId is { } propertyId
            ? await HttpContext.RequestServices.GetRequiredService<MarketingStudio>().CreatePropertyDraftAsync(scope, propertyId,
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

        return Ok(dtos);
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

    #endregion

    [HttpGet("{id:guid}/report")]
    public async Task<IActionResult> Report(Guid id)
    {
        var ct = HttpContext.RequestAborted;
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(ct);
        if (!orgId.HasValue) return Unauthorized();
        var campaign = await (await AccessibleAsync(orgId.Value)).SingleOrDefaultAsync(c => c.Id == id, ct);
        if (campaign == null) return NotFound();
        var metrics = await db.CampaignDeliveries.Where(d => d.OrgId == orgId.Value && d.CampaignId == id)
            .GroupBy(d => d.CampaignId).Select(g => new
            {
                Opened = g.Count(d => d.Opened),
                Clicked = g.Count(d => d.Clicked),
                Bounced = g.Count(d => d.Bounced),
                Unsubscribed = g.Count(d => d.UnsubscribedAt != null)
            }).SingleOrDefaultAsync(ct);
        return Ok(new
        {
            campaign.Id,
            campaign.Status,
            campaign.SentCount,
            campaign.ErrorCount,
            openedCount = metrics?.Opened ?? 0,
            clickedCount = metrics?.Clicked ?? 0,
            bouncedCount = metrics?.Bounced ?? 0,
            unsubscribeCount = metrics?.Unsubscribed ?? campaign.UnsubscribeCount
        });
    }

    private static CampaignDto MapToCampaignDto(Campaign campaign)
    {
        return new CampaignDto
        {
            Id = campaign.Id,
            PropertyId = campaign.PropertyId,
            SegmentId = campaign.SegmentId,
            SegmentName = campaign.Segment?.Name,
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
}

public record SegmentPreviewRequest
{
    public required Condition Condition { get; init; }
    public Guid? PropertyId { get; init; }
}

public record SegmentPreviewDto
{
    public int Count { get; init; }
    public int Matching { get; init; }
}

public record CreateCampaignRequest
{
    public Guid? PropertyId { get; init; }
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
}

public record ScheduleCampaignRequest
{
    public DateTime ScheduledAt { get; init; }
}

#endregion
