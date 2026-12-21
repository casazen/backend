using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

public sealed record MetaCompleteRequest(string? Code, string? State);

public sealed record MetaSelectRequest(string? PageId);

[ApiController]
[Route("api/campaigns/social")]
[FeatureGate(FeatureFlags.CrmMarketing)]
[FeatureGate(FeatureFlags.MarketingContentStudio)]
[FeatureGate(FeatureFlags.MarketingSocialPublishing)]
[Authorize(Policy = CasazenPolicies.Marketing)]
public sealed class MarketingSocialController(MarketingSocialService social, MarketingStudio studio, IOrgContextResolver orgs,
    IHostScopeResolver scopes) : ControllerBase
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

    [HttpGet]
    public Task<IActionResult> Status([FromQuery] bool refresh, CancellationToken ct) =>
        WithinScope(async scope => Ok(await social.StatusAsync(scope, refresh, ct)));

    [HttpPost("connect")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> Connect(CancellationToken ct) =>
        WithinScope(async scope => Ok(await social.ConnectAsync(scope, User.GetUserId(), ct)));

    [HttpDelete("connection")]
    public Task<IActionResult> Disconnect(CancellationToken ct) => WithinScope(async scope =>
    {
        await social.DisconnectAsync(scope, ct);
        return NoContent();
    });

    // The same entry point for every «Pubblica» (studio panel and social wizard): without a valid Meta connection it answers connect_required with
    // the login address, and the request runs by itself after the login.
    [HttpPost("assets/{id:guid}/publish")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> Publish(Guid id, PublishSocialRequest request, CancellationToken ct) =>
        WithinScope(async scope => Ok(await social.PublishAsync(scope, studio, id, request, User.GetUserId(), ct)));

    [HttpPost("meta/complete")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> MetaComplete(MetaCompleteRequest request, CancellationToken ct) => WithinScope(async scope =>
        User.GetUserId() is { } user ? Ok(await social.MetaCompleteAsync(scope, studio, user, request.Code ?? "", request.State ?? "", ct)) : Forbid());

    [HttpGet("meta/session")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> MetaSession(CancellationToken ct) => WithinScope(async scope =>
        User.GetUserId() is { } user ? Ok(await social.MetaSessionAsync(scope, user, ct)) : Forbid());

    [HttpPost("meta/select")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> MetaSelect(MetaSelectRequest request, CancellationToken ct) => WithinScope(async scope =>
        User.GetUserId() is { } user ? Ok(await social.MetaSelectAsync(scope, studio, user, request.PageId ?? "", ct)) : Forbid());

    [HttpGet("posts")]
    public Task<IActionResult> Posts([FromQuery] Guid? assetId, CancellationToken ct) =>
        WithinScope(async scope => Ok(await social.PostsAsync(scope, studio, assetId, ct)));

    [HttpGet("posts/list")]
    [FeatureGate(FeatureFlags.MarketingSocialHub)]
    public Task<IActionResult> List([FromQuery] string[]? status, [FromQuery] string? platform, [FromQuery] DateTime? from,
        [FromQuery] DateTime? to, [FromQuery] string? before, [FromQuery] int? take, CancellationToken ct) =>
        WithinScope(async scope => Ok(await social.ListPostsAsync(scope, studio, new SocialPostQuery(status, platform, from, to, before, take), ct)));

    [HttpPost("posts/{id:guid}/retry")]
    [FeatureGate(FeatureFlags.MarketingSocialHub)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> Retry(Guid id, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] RetrySocialRequest? request,
        CancellationToken ct) =>
        WithinScope(async scope => Ok(await social.RetryAsync(scope, studio, id, request ?? new RetrySocialRequest(), User.GetUserId(), ct)));

    [HttpPatch("posts/{id:guid}")]
    [FeatureGate(FeatureFlags.MarketingSocialHub)]
    public Task<IActionResult> Reschedule(Guid id, RescheduleSocialRequest request, CancellationToken ct) =>
        WithinScope(async scope => Ok(await social.RescheduleAsync(scope, studio, id, request, ct)));

    [HttpPost("posts/{id:guid}/cancel")]
    public Task<IActionResult> Cancel(Guid id, CancellationToken ct) => WithinScope(async scope =>
    {
        await social.CancelAsync(scope, studio, id, ct);
        return NoContent();
    });
}
