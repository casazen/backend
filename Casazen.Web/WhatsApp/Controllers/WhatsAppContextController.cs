using Casazen.Core.Features;
using Casazen.Core.Authorization;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[FeatureGate(FeatureFlags.WhatsAppHub)]
[ApiController]
[PrivateAnswer]
[Authorize(Policy = CasazenPolicies.BookingRead)]
[Route("api/messages/whatsapp/conversations/{threadId:guid}/context")]
public sealed class WhatsAppContextController(IOrgContextResolver orgs, IHostScopeResolver scopes,
    IAuthorizationService authorization, WhatsAppContextService context) : ControllerBase
{
    public sealed record SearchRequest(string? Search);
    public sealed record LinkRequest(ChatTarget Kind, Guid Id, bool Linked);

    [HttpPost("search")]
    [RequestSizeLimit(4096)]
    public async Task<ActionResult<ChatContextView>> Search(Guid threadId, SearchRequest request, CancellationToken ct)
    {
        var scope = await ScopeAsync(ct);
        if (scope is null) return Forbid();
        return Ok(await context.ReadAsync(scope, threadId, await AccessAsync(), request.Search, ct));
    }

    [HttpPut]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    public async Task<IActionResult> Link(Guid threadId, LinkRequest request, CancellationToken ct)
    {
        var scope = await ScopeAsync(ct);
        if (scope is null) return Forbid();
        await context.SetAsync(scope, threadId, await AccessAsync(), request.Kind, request.Id, request.Linked, ct);
        return NoContent();
    }

    [HttpPost("lead")]
    [Authorize(Policy = CasazenPolicies.BookingWrite)]
    [Authorize(Policy = CasazenPolicies.GuestWrite)]
    public async Task<IActionResult> SaveLead(Guid threadId, CancellationToken ct)
    {
        var scope = await ScopeAsync(ct);
        if (scope is null) return Forbid();
        await context.SaveLeadAsync(scope, threadId, await AccessAsync(), ct);
        return NoContent();
    }

    private async Task<ChatContextAccess> AccessAsync()
    {
        var guests = (await authorization.AuthorizeAsync(User, CasazenPolicies.GuestRead)).Succeeded;
        var trusted = (await authorization.AuthorizeAsync(User, CasazenPolicies.TrustedSupplierManage)).Succeeded;
        var properties = (await authorization.AuthorizeAsync(User, CasazenPolicies.PropertyRead)).Succeeded;
        return new(guests, trusted, properties);
    }

    private async Task<HostScope?> ScopeAsync(CancellationToken ct) =>
        await orgs.GetOrProvisionOrgIdAsync(ct) is { } orgId ? await scopes.ResolveHostScopeAsync(User, orgId, ct) : null;
}
