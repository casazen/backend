using System.ComponentModel.DataAnnotations;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Casazen.Web.Controllers;

public sealed class SupplierSiteRequest
{
    [Required]
    public bool? Enabled { get; init; }

    [Required, MaxLength(SupplierSite.DomainLimit)]
    public required string[] Domains { get; init; }
}

[ApiController]
[Route("api/supplier/showcase/site")]
[Authorize(Policy = CasazenPolicies.Supplier)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SupplierSiteController(
    ISupplierOrgContextResolver resolver,
    SupplierSiteService sites) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<SupplierSiteSettings>> Get(CancellationToken ct)
    {
        if (await resolver.GetLinkedSupplierOrgIdAsync(ct) is not { } orgId ||
            await sites.GetAsync(orgId, ct) is not { } site)
            return this.ApiProblem(404, ProblemCodes.NotFound, "SupplierProfileNotFound");
        return Ok(site);
    }

    [HttpPut]
    [EnableRateLimiting(RateLimitPolicies.SupplierShowcaseSave)]
    [RequestSizeLimit(4096)]
    public async Task<ActionResult<SupplierSiteSettings>> Put([FromBody] SupplierSiteRequest request, CancellationToken ct)
    {
        if (await resolver.GetLinkedSupplierOrgIdAsync(ct) is not { } orgId)
            return this.ApiProblem(404, ProblemCodes.NotFound, "SupplierProfileNotFound");
        if (SupplierSite.Create(request.Enabled == true, request.Domains) is not { } site)
        {
            ModelState.AddModelError("domains", "supplier_domain_invalid");
            return ValidationProblem(ModelState);
        }
        if (await sites.SaveAsync(orgId, site, ct) is not { } saved)
            return Forbid();
        return Ok(saved);
    }
}
