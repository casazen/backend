using System.ComponentModel.DataAnnotations;
using Casazen.Core.Features;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/admin/platform-issuance/settings")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
[FeatureGate(FeatureFlags.StaffConsole)]
[FeatureGate(FeatureFlags.PlatformFiscalAutomation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(32 * 1024)]
public sealed class PlatformBillingSettingsController(PlatformBillingSettingsService settings) : ControllerBase
{
    [HttpGet]
    public Task<PlatformSetup> Get(CancellationToken ct) => settings.GetForStaffAsync(ct);

    [HttpPut]
    public async Task<ActionResult<PlatformSetup>> Save([FromBody] PlatformSettingsUpdate request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } actor) return Forbid();
        return await settings.SaveAsync(request, actor, ct);
    }

    [HttpPost("test")]
    public async Task<ActionResult<PlatformConnection>> Test(CancellationToken ct)
    {
        if (User.GetUserId() is not { } actor) return Forbid();
        return await settings.TestAsync(actor, ct);
    }

    public sealed record ActivationRequest(Guid Version, [Required, EmailAddress, MaxLength(254)] string Email, bool Confirm);

    [HttpPost("activate")]
    public async Task<ActionResult<PlatformConnection>> Activate([FromBody] ActivationRequest request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } actor) return Forbid();
        return await settings.ActivateAsync(request.Version, request.Email, request.Confirm, actor, ct);
    }

    public sealed record StorageTestRequest(Guid Version);

    [HttpPost("storage/test")]
    [FeatureGate(FeatureFlags.SdiSubmission)]
    public async Task<ActionResult<PlatformConnection>> TestStorage([FromBody] StorageTestRequest request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } actor) return Forbid();
        return await settings.TestStorageAsync(request.Version, actor, ct);
    }

    [HttpPost("storage/activate")]
    [FeatureGate(FeatureFlags.SdiSubmission)]
    public async Task<ActionResult<PlatformConnection>> ActivateStorage([FromBody] ActivationRequest request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } actor) return Forbid();
        return await settings.ActivateStorageAsync(request.Version, request.Email, request.Confirm, actor, ct);
    }
}
