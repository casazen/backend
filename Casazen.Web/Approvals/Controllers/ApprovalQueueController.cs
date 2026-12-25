using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Outside;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Casazen.Web.DTOs.ApprovalQueue;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/approval-queue")]
[Authorize(Policy = CasazenPolicies.ApprovalQueueAccess)]
[PrivateAnswer]
public class ApprovalQueueController(
    IApprovalQueueService approvalQueueService,
    ITenantContext tenantContext,
    IHostScopeResolver hostScopeResolver,
    ILogger<ApprovalQueueController> logger,
    IAuthorizationService authorization,
    AppDbContext db) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(IEnumerable<ApprovalQueueItemDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IEnumerable<ApprovalQueueItemDto>>> GetPendingItems(CancellationToken cancellationToken)
    {
        var scope = await ResolveScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;

        var (other, marketing) = await PermissionsAsync();
        if (!other && !marketing) return Forbid();
        var items = (await approvalQueueService.GetPendingAsync(scope.Value!, cancellationToken))
            .Where(item => item.ItemType == ApprovalItemTypes.Campaign ? marketing : other)
            .ToList();

        var modules = HttpContext.Features.Get<CommercialEntitlements>()?.Modules ?? [];
        var available = items.Where(i => CommercialEndpointModules.ApprovalModules(i.ItemType, i.ThreadKey).All(modules.Contains)).ToList();
        return Ok(await ViewAsync(scope.Value!, available, null, cancellationToken));
    }

    [HttpPut("{id}/edit")]
    [RequestSizeLimit(262144)]
    [ProducesResponseType(typeof(ApprovalQueueItemDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ApprovalQueueItemDto>> EditItem(Guid id, [FromBody] EditApprovalItemDto dto, CancellationToken cancellationToken)
    {
        var scope = await ResolveScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;
        var access = await CheckItemAsync(id, scope.Value!, cancellationToken);
        if (access != null) return access;

        var userId = User.GetUserId();
        if (string.IsNullOrEmpty(userId))
            return UserIdMissing();

        var text = dto.Text;
        // Read within the caller's reach: an item of a property it does not reach is a 404 from the queue, before its format or its body is looked at.
        var target = await db.ApprovalQueueItems.AsNoTracking().Where(i => i.Id == id && i.OrgId == scope.Value!.OrgId)
            .InScope(scope.Value!, db.Properties)
            .Select(i => new { i.ItemType, i.ItemId, i.ContentText, i.EditedContentText }).SingleOrDefaultAsync(cancellationToken);
        if (target?.ItemType == ApprovalItemTypes.Campaign)
        {
            var format = dto.BodyFormat?.Trim().ToLowerInvariant();
            if (format is not (null or "text" or "html"))
                return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, ApprovalQueueRules.EditInvalidCode, "ApprovalEditInvalid");
            // A text the rules refuse is left as it is: the queue answers it with its own refusal.
            if (ApprovalQueueRules.TryParseCampaignText(text, out var subject, out var body))
            {
                var studio = HttpContext.RequestServices.GetRequiredService<MarketingStudio>();
                if (format == "text")
                {
                    text = ApprovalQueueRules.CampaignTextOf(subject, await studio.CampaignBodyFromTextAsync(scope.Value!, target.ItemId, body, cancellationToken));
                }
                else if (body != BodyOf(target.EditedContentText ?? target.ContentText) && body != BodyOf(target.ContentText))
                {
                    // Only a body that changes here is cleaned: the server's own layout (a studio version, the hidden preheader) does not pass
                    // the cleaner unchanged, so a change of the subject alone keeps it byte for byte.
                    var clean = await studio.SanitizeCampaignBodyAsync(scope.Value!, target.ItemId, body, cancellationToken);
                    if (clean.Length == 0)
                        return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, ApprovalQueueRules.EditInvalidCode, "ApprovalEditInvalid");
                    text = ApprovalQueueRules.CampaignTextOf(subject, clean);
                }
            }
        }

        var item = await approvalQueueService.EditAsync(scope.Value!, id, text, userId, cancellationToken);

        logger.LogInformation("User {UserId} edited approval queue item {ItemId} of type {ItemType}", userId, id, item.ItemType);

        return Ok((await ViewAsync(scope.Value!, [item], null, cancellationToken))[0]);
    }

    private static string? BodyOf(string text) =>
        ApprovalQueueRules.TryParseCampaignText(text, out _, out var body) ? body : null;

    // The list is refreshed with the answer of an edit or a decision, so every answer carries the same fields as the list.
    private async Task<List<ApprovalQueueItemDto>> ViewAsync(HostScope scope, IReadOnlyCollection<ApprovalQueueItem> items, string? actionResult,
        CancellationToken ct)
    {
        var campaigns = items.Where(i => i.ItemType == ApprovalItemTypes.Campaign).Select(i => i.ItemId).Distinct().ToList();
        var studioAssets = campaigns.Count > 0 && HttpContext.RequestServices.GetService<MarketingStudio>() is { ContentStudioEnabled: true } studio
            ? await studio.StudioAssetsOfCampaignsAsync(scope, campaigns, ct)
            : [];
        var agentItems = items.Where(i => i.ItemType == ApprovalItemTypes.AgentAction).Select(i => i.ItemId).ToList();
        IReadOnlySet<Guid> fromAssistants = agentItems.Count > 0
            ? await HttpContext.RequestServices.GetRequiredService<AgentOutsideRequests>().AmongAsync(scope.OrgId, agentItems, ct)
            : new HashSet<Guid>();
        return items.Select(i => ApprovalQueueItemDto.From(i, actionResult,
            i.ItemType == ApprovalItemTypes.Campaign && studioAssets.TryGetValue(i.ItemId, out var asset) ? asset : null,
            i.ItemType != ApprovalItemTypes.AgentAction ? null : fromAssistants.Contains(i.ItemId) ? "assistant" : "flow")).ToList();
    }

    [HttpPost("{id}/approve")]
    [ProducesResponseType(typeof(ApprovalQueueItemDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<ApprovalQueueItemDto>> ApproveItem(Guid id, CancellationToken cancellationToken)
    {
        var scope = await ResolveScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;
        var access = await CheckItemAsync(id, scope.Value!, cancellationToken);
        if (access != null) return access;

        var userId = User.GetUserId();
        if (string.IsNullOrEmpty(userId))
            return UserIdMissing();

        var decision = await approvalQueueService.ApproveAsync(scope.Value!, id, userId, cancellationToken);

        logger.LogInformation(
            "User {UserId} approved approval queue item {ItemId} of type {ItemType}: action {OriginAction} {State}",
            userId,
            id,
            decision.Item.ItemType,
            decision.Item.OriginAction,
            decision.ActionState ?? "(none)");

        return Ok((await ViewAsync(scope.Value!, [decision.Item], decision.ActionState, cancellationToken))[0]);
    }

    [HttpPost("{id}/reject")]
    [ProducesResponseType(typeof(ApprovalQueueItemDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ApprovalQueueItemDto>> RejectItem(
        Guid id,
        [FromBody] RejectApprovalItemDto dto,
        CancellationToken cancellationToken)
    {
        var scope = await ResolveScopeAsync(cancellationToken);
        if (scope.Problem is not null)
            return scope.Problem;
        var access = await CheckItemAsync(id, scope.Value!, cancellationToken);
        if (access != null) return access;

        var userId = User.GetUserId();
        if (string.IsNullOrEmpty(userId))
            return UserIdMissing();

        var item = await approvalQueueService.RejectAsync(scope.Value!, id, userId, dto.Reason, cancellationToken);

        logger.LogInformation("User {UserId} rejected approval queue item {ItemId} of type {ItemType}", userId, id, item.ItemType);

        return Ok((await ViewAsync(scope.Value!, [item], null, cancellationToken))[0]);
    }

    private async Task<(bool Other, bool Marketing)> PermissionsAsync()
    {
        bool other = (await authorization.AuthorizeAsync(User, CasazenPolicies.ApprovalDecide)).Succeeded;
        bool marketing = (await authorization.AuthorizeAsync(User, CasazenPolicies.Marketing)).Succeeded;
        marketing = marketing && HttpContext.Features.Get<CommercialEntitlements>()?.Modules.Contains("crm") == true;
        return (other, marketing);
    }

    private async Task<ActionResult?> CheckItemAsync(Guid id, HostScope scope, CancellationToken ct)
    {
        var (other, marketing) = await PermissionsAsync();
        if (!other && !marketing) return Forbid();
        var type = await db.ApprovalQueueItems.Where(i => i.Id == id && i.OrgId == scope.OrgId)
            .Select(i => i.ItemType).SingleOrDefaultAsync(ct);
        if (type != null && !(type == ApprovalItemTypes.Campaign ? marketing : other)) return NotFound();
        return null;
    }

    private async Task<(HostScope? Value, ObjectResult? Problem)> ResolveScopeAsync(CancellationToken cancellationToken)
    {
        var orgId = tenantContext.OrgId ?? Guid.Empty;
        if (orgId == Guid.Empty)
        {
            return (null, this.ApiProblem(
                StatusCodes.Status401Unauthorized,
                ProblemCodes.Unauthorized,
                "OrgContextRequired"));
        }

        var scope = await hostScopeResolver.ResolveHostScopeAsync(User, orgId, cancellationToken);
        return scope is null
            ? (null, this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden"))
            : (scope, null);
    }

    private ObjectResult UserIdMissing() =>
        this.ApiProblem(StatusCodes.Status401Unauthorized, ProblemCodes.Unauthorized, "UserIdMissing");
}
