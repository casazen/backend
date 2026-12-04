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
    public async Task<ActionResult<GuestSegmentDto>> CreateSegment([FromBody] CreateSegmentRequest request)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        if (RejectInvalidCondition(request.Condition) is { } invalid)
            return invalid;

        var conditionJson = JsonSerializer.Serialize(request.Condition);

        var segment = new GuestSegment
        {
            OrgId = orgId.Value,
            Name = request.Name,
            ConditionJson = conditionJson,
            CreatedAt = DateTime.UtcNow
        };

        db.GuestSegments.Add(segment);
        await db.SaveChangesAsync(HttpContext.RequestAborted);

        return Ok(new GuestSegmentDto
        {
            Id = segment.Id,
            Name = segment.Name,
            Condition = request.Condition,
            CreatedAt = segment.CreatedAt
        });
    }

    [HttpGet("segments")]
    [ProducesResponseType(typeof(List<GuestSegmentDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<GuestSegmentDto>>> GetSegments()
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        var segments = await db.GuestSegments
            .Where(s => s.OrgId == orgId.Value)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(HttpContext.RequestAborted);

        var dtos = segments.Select(s => new GuestSegmentDto
        {
            Id = s.Id,
            Name = s.Name,
            Condition = JsonSerializer.Deserialize<Condition>(s.ConditionJson),
            CreatedAt = s.CreatedAt
        }).ToList();

        return Ok(dtos);
    }

    [HttpGet("segments/{id}/preview")]
    [ProducesResponseType(typeof(SegmentPreviewDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SegmentPreviewDto>> PreviewSegment(Guid id, [FromQuery] Guid? propertyId = null)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        var scope = await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, HttpContext.RequestAborted);
        if (scope is null)
            return Unauthorized();

        var count = await campaignService.PreviewCountAsync(id, orgId.Value, scope, HttpContext.RequestAborted, propertyId);

        return Ok(new SegmentPreviewDto { Count = count });
    }

    [HttpPost("segments/preview")]
    [ProducesResponseType(typeof(SegmentPreviewDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<SegmentPreviewDto>> PreviewCondition([FromBody] SegmentPreviewRequest request)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        if (RejectInvalidCondition(request.Condition) is { } invalid)
            return invalid;

        var scope = await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, HttpContext.RequestAborted);
        if (scope is null)
            return Unauthorized();

        var count = await campaignService.PreviewConditionCountAsync(request.Condition, orgId.Value, scope, HttpContext.RequestAborted, request.PropertyId);

        return Ok(new SegmentPreviewDto { Count = count });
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
}

public record SegmentPreviewRequest
{
    public required Condition Condition { get; init; }
    public Guid? PropertyId { get; init; }
}

public record SegmentPreviewDto
{
    public int Count { get; init; }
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
