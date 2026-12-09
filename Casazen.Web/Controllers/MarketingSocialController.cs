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

    [HttpPost("posts/{id:guid}/cancel")]
    public Task<IActionResult> Cancel(Guid id, CancellationToken ct) => WithinScope(async scope =>
    {
        await social.CancelAsync(scope, studio, id, ct);
        return NoContent();
    });
}
