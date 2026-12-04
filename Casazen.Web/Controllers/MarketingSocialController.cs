using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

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
    public Task<IActionResult> Connect(CancellationToken ct) =>
        WithinScope(async scope => Ok(new { url = (await social.ConnectAsync(scope, ct)).AbsoluteUri }));

    [HttpPost("assets/{id:guid}/publish")]
    public Task<IActionResult> Publish(Guid id, PublishSocialRequest request, CancellationToken ct) =>
        WithinScope(async scope => Ok(await social.PublishAsync(scope, studio, id, request, User.GetUserId(), ct)));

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
