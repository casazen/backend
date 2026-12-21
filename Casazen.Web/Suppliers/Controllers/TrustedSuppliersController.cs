using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/trusted-suppliers")]
[Authorize(Policy = CasazenPolicies.TrustedSupplierManage)]
public class TrustedSuppliersController(
    ITrustedSupplierService trustedSupplierService,
    IOrgContextResolver orgContextResolver) : ControllerBase
{
    /// <summary>
    /// Invites a supplier to become a trusted supplier of the agency (bug #977): the supplier gets the email of a supplier
    /// invite and, signed in with that email, registers (or, already registered, confirms) on the page of the link; the
    /// relation appears in the list then. The link token is only in the email. Errors: 422
    /// <c>trusted_supplier_invite_email_invalid</c>, <c>trusted_supplier_property_invalid</c>,
    /// <c>trusted_supplier_invite_comune_missing</c>; 409 <c>trusted_supplier_already_added</c>, <c>duplicate_invite</c>.
    /// </summary>
    /// <param name="request">Supplier email and property scope.</param>
    /// <returns>The invite and its expiry.</returns>
    [HttpPost("invite")]
    [ProducesResponseType(typeof(InviteSupplierResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<InviteSupplierResponse>> InviteSupplier([FromBody] InviteSupplierRequestDto request)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        var actorUserId = User.GetUserId() ?? string.Empty;

        var result = await trustedSupplierService.InviteSupplierAsync(
            orgId.Value,
            new InviteSupplierRequest(request.Email, request.PropertyIds ?? [], request.VatNumber, request.FiscalCode, request.Phone,
                request.DelegatedAccess),
            actorUserId);

        return Ok(new InviteSupplierResponse(result.InviteId, result.ExpiresAt));
    }

    [HttpGet]
    [ProducesResponseType(typeof(List<TrustedSupplierDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<List<TrustedSupplierDto>>> GetTrustedSuppliers()
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        var suppliers = await trustedSupplierService.GetTrustedSuppliersAsync(orgId.Value);

        var dtos = suppliers.Select(s => new TrustedSupplierDto
        {
            Id = s.Id,
            SupplierOrgId = s.SupplierOrgId,
            SupplierName = s.SupplierName,
            HostOrigin = s.HostOrigin,
            AutoAcceptEnabled = s.AutoAcceptEnabled,
            DelegatedAccessEnabled = s.DelegatedAccessEnabled,
            AssignedPropertyIds = s.AssignedPropertyIds,
            Priority = s.Priority,
            VisibleInMarketplace = s.VisibleInMarketplace,
            CreatedAt = s.CreatedAt
        }).ToList();

        return Ok(dtos);
    }

    [HttpPut("{id}/visibility")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateVisibility(Guid id, [FromBody] UpdateVisibilityRequest request)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        var actorUserId = User.GetUserId() ?? string.Empty;

        await trustedSupplierService.UpdateMarketplaceVisibilityAsync(orgId.Value, id, request.Visible, actorUserId);

        return NoContent();
    }

    [HttpPut("{id:guid}/auto-accept")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateAutoAccept(Guid id, [FromBody] UpdateAutoAcceptRequest request)
    {
        var cancellationToken = HttpContext.RequestAborted;
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null)
            return Unauthorized();

        await trustedSupplierService.UpdateAutoAcceptAsync(orgId.Value, id, request.Enabled, cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Lets the org's admins work in the portal of this trusted supplier for it (services, agenda and the org's own requests), or stops
    /// it. Behind <c>Features:SupplierDelegatedAccess</c> (404 while off). 404 <c>trusted_supplier_not_found</c>.
    /// </summary>
    [HttpPut("{id:guid}/delegated-access")]
    [FeatureGate(FeatureFlags.SupplierDelegatedAccess)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateDelegatedAccess(Guid id, [FromBody] UpdateDelegatedAccessRequest request)
    {
        var cancellationToken = HttpContext.RequestAborted;
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null)
            return Unauthorized();

        await trustedSupplierService.UpdateDelegatedAccessAsync(
            orgId.Value, id, request.Enabled, User.GetUserId() ?? string.Empty, cancellationToken);
        return NoContent();
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RemoveTrustedSupplier(Guid id)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(HttpContext.RequestAborted);
        if (orgId is null)
            return Unauthorized();

        var actorUserId = User.GetUserId() ?? string.Empty;

        await trustedSupplierService.RemoveTrustedSupplierAsync(orgId.Value, id, actorUserId);

        return NoContent();
    }
}

public sealed record InviteSupplierRequestDto(string Email, List<Guid>? PropertyIds,
    [System.ComponentModel.DataAnnotations.MaxLength(32)] string? VatNumber = null,
    [System.ComponentModel.DataAnnotations.MaxLength(24)] string? FiscalCode = null,
    [System.ComponentModel.DataAnnotations.MaxLength(50)] string? Phone = null,
    bool DelegatedAccess = false);
public sealed record InviteSupplierResponse(Guid InviteId, DateTime ExpiresAt);
public sealed record UpdateVisibilityRequest(bool Visible);
public sealed record UpdateAutoAcceptRequest([property: System.Text.Json.Serialization.JsonRequired] bool Enabled);
public sealed record UpdateDelegatedAccessRequest([property: System.Text.Json.Serialization.JsonRequired] bool Enabled);

public sealed class TrustedSupplierDto
{
    public Guid Id { get; set; }
    public Guid SupplierOrgId { get; set; }
    public List<Guid> AssignedPropertyIds { get; set; } = new();
    public string? SupplierName { get; set; }
    public bool HostOrigin { get; set; }
    public bool AutoAcceptEnabled { get; set; }
    public bool DelegatedAccessEnabled { get; set; }
    public int Priority { get; set; }
    public bool VisibleInMarketplace { get; set; }
    public DateTime CreatedAt { get; set; }
}
