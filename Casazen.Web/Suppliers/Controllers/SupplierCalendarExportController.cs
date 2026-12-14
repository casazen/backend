using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/supplier/calendar/export")]
[Authorize(Policy = CasazenPolicies.Supplier)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SupplierCalendarExportController(
    ISupplierOrgContextResolver resolver,
    SupplierCalendarExportService export) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Rotate(CancellationToken ct)
    {
        var orgId = await resolver.GetLinkedSupplierOrgIdAsync(ct);
        if (orgId is null || await export.RotateAsync(orgId.Value, ct) is not { } token)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "SupplierProfileNotFound");

        return Ok(new { token });
    }

    [HttpDelete]
    public async Task<IActionResult> Revoke(CancellationToken ct)
    {
        var orgId = await resolver.GetLinkedSupplierOrgIdAsync(ct);
        if (orgId is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "SupplierProfileNotFound");

        await export.RevokeAsync(orgId.Value, ct);
        return NoContent();
    }
}
