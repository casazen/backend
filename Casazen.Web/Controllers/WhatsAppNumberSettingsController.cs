using Casazen.Core.Features;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Casazen.Web.Controllers;

[FeatureGate(FeatureFlags.WhatsAppHub)]
[ApiController]
[PrivateAnswer]
[Authorize(Policy = CasazenPolicies.BookingRead)]
[Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
[Route("api/settings/whatsapp/numbers")]
public sealed class WhatsAppNumberSettingsController(IOrgContextResolver orgs, WhatsAppNumberDirectory numbers) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (await orgs.GetOrProvisionOrgIdAsync(ct) is not { } org) return Forbid();
        return Ok(new { ready = numbers.SetupReady, numbers = await numbers.ListAsync(org, ct) });
    }

    [HttpPut("{id}")]
    [EnableRateLimiting(RateLimitPolicies.HostMessageSend)]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> Save(string id, WhatsAppNumberInput input, CancellationToken ct)
    {
        if (await orgs.GetOrProvisionOrgIdAsync(ct) is not { } org) return Forbid();
        await numbers.SaveAsync(org, id, input, ct);
        return NoContent();
    }

    [HttpPost("{id}/verify")]
    [EnableRateLimiting(RateLimitPolicies.HostMessageSend)]
    public async Task<IActionResult> Verify(string id, CancellationToken ct)
    {
        if (await orgs.GetOrProvisionOrgIdAsync(ct) is not { } org) return Forbid();
        await numbers.VerifyAsync(org, id, ct);
        return NoContent();
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Disconnect(string id, [FromQuery] Guid? revision, CancellationToken ct)
    {
        if (await orgs.GetOrProvisionOrgIdAsync(ct) is not { } org) return Forbid();
        await numbers.DisconnectAsync(org, id, revision, ct);
        return NoContent();
    }
}
