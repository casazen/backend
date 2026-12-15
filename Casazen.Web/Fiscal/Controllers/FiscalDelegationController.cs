using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

public sealed class SetFiscalDelegationRequest
{
    public required bool Delegated { get; init; }
}

[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/fiscal/delegation")]
[Authorize(Policy = CasazenPolicies.PaymentRead)]
public sealed class FiscalDelegationController(
    IFiscalDelegationService delegation,
    IOrgContextResolver organizations) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<FiscalDelegationState>> Get(CancellationToken ct)
    {
        if (await organizations.GetOrProvisionOrgIdAsync(ct) is not Guid orgId)
            return Unauthorized();
        return Ok(await delegation.GetAsync(orgId, ct));
    }

    [HttpPut]
    [Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
    public async Task<ActionResult<FiscalDelegationState>> Put([FromBody] SetFiscalDelegationRequest request, CancellationToken ct)
    {
        if (User.GetUserId() is not string userId || await organizations.GetOrProvisionOrgIdAsync(ct) is not Guid orgId)
            return Unauthorized();
        return Ok(await delegation.SetAsync(orgId, request.Delegated, userId, ct));
    }
}

[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/supplier/fiscal")]
[Authorize(Policy = CasazenPolicies.Supplier)]
public sealed class SupplierFiscalController(
    IFiscalDelegationService delegation,
    ISupplierOrgContextResolver suppliers) : ControllerBase
{
    [HttpGet("profile")]
    public async Task<ActionResult<SupplierFiscalProfile>> GetProfile(CancellationToken ct)
    {
        if (await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId)
            return NotFound();
        return Ok(await delegation.GetSupplierProfileAsync(orgId, ct));
    }

    [HttpPut("profile")]
    public async Task<ActionResult<SupplierFiscalProfile>> PutProfile([FromBody] SupplierFiscalProfile request, CancellationToken ct)
    {
        if (User.GetUserId() is not string userId || await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId)
            return NotFound();
        return Ok(await delegation.SaveSupplierProfileAsync(orgId, request, userId, ct));
    }

    [HttpGet("delegation")]
    public async Task<ActionResult<FiscalDelegationState>> GetDelegation(CancellationToken ct)
    {
        if (await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId)
            return NotFound();
        return Ok(await delegation.GetAsync(orgId, ct));
    }

    [HttpPut("delegation")]
    public async Task<ActionResult<FiscalDelegationState>> PutDelegation([FromBody] SetFiscalDelegationRequest request, CancellationToken ct)
    {
        if (User.GetUserId() is not string userId || await suppliers.GetLinkedSupplierOrgIdAsync(ct) is not Guid orgId)
            return NotFound();
        return Ok(await delegation.SetAsync(orgId, request.Delegated, userId, ct));
    }
}
