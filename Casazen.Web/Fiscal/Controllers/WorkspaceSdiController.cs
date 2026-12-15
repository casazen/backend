using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/admin/workspace-sdi")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
[FeatureGate(FeatureFlags.StaffConsole)]
[FeatureGate(FeatureFlags.SdiSubmission)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(32 * 1024)]
public sealed class AdminWorkspaceSdiController(WorkspaceSdiAccess access) : ControllerBase
{
    [HttpGet("settings")]
    public Task<WorkspaceSdiSettings> Get(CancellationToken ct) => access.DashboardAsync(ct);

    [HttpPut("settings")]
    public async Task<ActionResult<WorkspaceSdiSettings>> Save([FromBody] WorkspaceSdiUpdate update, CancellationToken ct)
    {
        if (User.GetUserId() is not { } user) return Forbid();
        return await access.SaveAsync(update, user, ct);
    }

    [HttpPost("check")]
    public async Task<ActionResult<PlatformConnection>> Check(CancellationToken ct)
    {
        if (User.GetUserId() is not { } user) return Forbid();
        return await access.CheckAsync(user, ct);
    }

    [HttpGet("issuers")]
    public Task<IReadOnlyList<WorkspaceIssuerSummary>> Issuers(CancellationToken ct) => access.RegisteredIssuersAsync(ct);

    [HttpPost("issuers/{id:guid}/revoke")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken ct)
    {
        if (User.GetUserId() is not { } user) return Forbid();
        await access.RevokeRegistrationAsync(id, user, ct);
        return NoContent();
    }
}

public sealed record ActivateWorkspaceIssuer(Guid ProfileId, [Required, EmailAddress, MaxLength(254)] string Email, bool Confirm);
public sealed record RevokeWorkspaceIssuer(Guid ProfileId);

[ApiController]
[Route("api/fiscal/openapi")]
[Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
[FeatureGate(FeatureFlags.FiscalDocumentIssuance)]
[FeatureGate(FeatureFlags.SdiSubmission)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WorkspaceSdiController(WorkspaceSdiAccess access, IOrgContextResolver organizations) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<WorkspaceSdiState>> Get(CancellationToken ct)
    {
        if (await organizations.GetOrProvisionOrgIdAsync(ct) is not Guid orgId) return Forbid();
        return await access.DescribeAsync(orgId, OrgType.Host, ct);
    }

    [HttpPost("activate")]
    public async Task<ActionResult<PlatformConnection>> Activate([FromBody] ActivateWorkspaceIssuer request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } user || await organizations.GetOrProvisionOrgIdAsync(ct) is not Guid orgId) return Forbid();
        return await access.ActivateAsync(orgId, OrgType.Host, request.ProfileId, request.Email, request.Confirm, user, ct);
    }

    [HttpPost("revoke")]
    public async Task<IActionResult> Revoke([FromBody] RevokeWorkspaceIssuer request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } user || await organizations.GetOrProvisionOrgIdAsync(ct) is not Guid orgId) return Forbid();
        await access.RevokeAsync(orgId, OrgType.Host, request.ProfileId, user, ct);
        return NoContent();
    }
}

[ApiController]
[Route("api/supplier/fiscal/openapi")]
[Authorize(Policy = CasazenPolicies.Supplier)]
[FeatureGate(FeatureFlags.FiscalDocumentIssuance)]
[FeatureGate(FeatureFlags.SdiSubmission)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SupplierWorkspaceSdiController(WorkspaceSdiAccess access, ISupplierOrgContextResolver suppliers) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<WorkspaceSdiState>> Get(CancellationToken ct)
    {
        if (await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId) return NotFound();
        return await access.DescribeAsync(orgId, OrgType.Supplier, ct);
    }

    [HttpPost("activate")]
    public async Task<ActionResult<PlatformConnection>> Activate([FromBody] ActivateWorkspaceIssuer request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } user || await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId) return Forbid();
        return await access.ActivateAsync(orgId, OrgType.Supplier, request.ProfileId, request.Email, request.Confirm, user, ct);
    }

    [HttpPost("revoke")]
    public async Task<IActionResult> Revoke([FromBody] RevokeWorkspaceIssuer request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } user || await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId) return Forbid();
        await access.RevokeAsync(orgId, OrgType.Supplier, request.ProfileId, user, ct);
        return NoContent();
    }
}
