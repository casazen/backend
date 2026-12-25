using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Web.Agents.Support;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Properties.Controllers;

[ApiController]
[Route("api/properties/export")]
[Authorize(Policy = CasazenPolicies.SharedPropertyRead)]
[FeatureGate(FeatureFlags.PropertyGeneralDetails)]
public class PropertyExportController(
    IPropertySheetActionsService sheetActions,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    TimeProvider timeProvider) : ControllerBase
{
    [HttpGet]
    [RecordsExport("property")]
    [Produces(PropertyExportCsv.ContentType)]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK, PropertyExportCsv.ContentType)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Export([FromQuery] Guid? propertyId, CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null || await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken) is not { } scope)
            return this.ApiProblem(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, "Forbidden");

        var properties = await sheetActions.ListForExportAsync(scope, propertyId, cancellationToken);
        if (propertyId is not null && properties.Count == 0)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "PropertyNotFound");

        var agencyLateArrival = properties.Count == 0 ? null : await sheetActions.FindAgencyLateArrivalAsync(properties[0], cancellationToken);
        Response.Headers.CacheControl = "private, no-store";
        return File(
            PropertyExportCsv.Write(properties, agencyLateArrival),
            PropertyExportCsv.ContentType,
            PropertyExportCsv.FileName(DateOnly.FromDateTime(timeProvider.TodayInRome())));
    }
}
