using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/campaigns/studio/templates")]
[FeatureGate(FeatureFlags.CrmMarketing)]
[FeatureGate(FeatureFlags.MarketingContentStudio)]
[FeatureGate(FeatureFlags.MarketingEmailTemplates)]
[Authorize(Policy = CasazenPolicies.Marketing)]
public sealed class MarketingTemplatesController(MarketingStudio studio, IOrgContextResolver orgs, IHostScopeResolver scopes) : ControllerBase
{
    private async Task<IActionResult> WithinScope(Func<HostScope, Task<IActionResult>> action)
    {
        var ct = HttpContext.RequestAborted;
        var org = await orgs.GetOrProvisionOrgIdAsync(ct);
        if (org is null) return Unauthorized();
        var scope = await scopes.ResolveHostScopeAsync(User, org.Value, ct);
        return scope is null ? Forbid() : await action(scope);
    }

    // A content made from a template is a version that names its author, and so is the edit of a campaign waiting for approval.
    private Task<IActionResult> AsAuthor(Func<string, Task<IActionResult>> action) =>
        User.GetUserId() is { Length: > 0 } userId
            ? action(userId)
            : Task.FromResult<IActionResult>(this.ApiProblem(StatusCodes.Status401Unauthorized, ProblemCodes.Unauthorized, "UserIdMissing"));

    [HttpGet]
    public Task<IActionResult> List([FromQuery] string? language, CancellationToken ct) =>
        WithinScope(async scope => Ok(await studio.TemplatesAsync(scope, language, ct)));

    [HttpPost("proposal")]
    [AiRateLimit]
    public Task<IActionResult> Propose(TemplateProposalRequest request, CancellationToken ct) =>
        WithinScope(async scope => Ok(await studio.ProposeTemplateAsync(scope, request, ct)));

    [HttpPost]
    public Task<IActionResult> Create(TemplateWrite write, CancellationToken ct) =>
        AsAuthor(userId => WithinScope(async scope => Ok(await studio.CreateTemplateAsync(scope, write, userId, ct))));

    [HttpPut("{id:guid}")]
    public Task<IActionResult> Update(Guid id, TemplateWrite write, CancellationToken ct) =>
        WithinScope(async scope => Ok(await studio.UpdateTemplateAsync(scope, id, write, ct)));

    [HttpDelete("{id:guid}")]
    public Task<IActionResult> Delete(Guid id, CancellationToken ct) => WithinScope(async scope =>
    {
        await studio.DeleteTemplateAsync(scope, id, ct);
        return NoContent();
    });

    [HttpPost("apply")]
    public Task<IActionResult> Apply(TemplateApply apply, CancellationToken ct) =>
        AsAuthor(userId => WithinScope(async scope => Ok(await studio.ApplyTemplateAsync(scope, apply, userId, ct))));

    [HttpPost("preview")]
    public Task<IActionResult> Preview(TemplateApply apply, CancellationToken ct) =>
        WithinScope(async scope => Ok(await studio.PreviewTemplateAsync(scope, apply, ct)));
}
