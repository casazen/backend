using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Services;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs;
using Casazen.Web.Infrastructure;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/properties/{id:guid}")]
[Authorize(Policy = CasazenPolicies.SharedPropertyWrite)]
[FeatureGate(FeatureFlags.PropertyGeneralDetails)]
public class PropertySheetActionsController(
    IPropertyService propertyService,
    IPropertySheetActionsService sheetActions,
    IEntitlementService entitlementService,
    IAuthorizationService hostAuthorizationService,
    IOrgContextResolver orgContextResolver,
    IStringLocalizer<SharedResources> localizer,
    ILogger<PropertySheetActionsController> logger) : ControllerBase
{
    [HttpPost("duplicate")]
    [ProducesResponseType(typeof(PropertyResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PropertyResponse>> Duplicate(
        Guid id,
        [FromBody] DuplicatePropertyRequest? request,
        CancellationToken cancellationToken)
    {
        var userId = User.GetUserId();
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (string.IsNullOrEmpty(userId) || orgId is null)
            return Unauthorized();

        var source = await propertyService.GetPropertyRecordAsync(id);
        if (source is null || source.OrgId != orgId.Value)
            return this.ApiProblem(StatusCodes.Status404NotFound, "property_not_found", "PropertyNotFound");

        if (!await hostAuthorizationService.IsAuthorizedAsync(User, HostResource.ForProperty(source), SharedPropertyOperations.Write))
            return Forbid();

        var name = string.IsNullOrWhiteSpace(request?.Name)
            ? PropertyCopy.NameOf(source.Name, localizer["PropertyCopyNameSuffix"].Value)
            : request.Name.Trim();
        var copy = PropertyCopy.For(source, userId, name, request?.Unit);

        var created = await entitlementService.CreatePropertyWithinLimitAsync(
            orgId.Value,
            () => propertyService.CreatePropertyAsync(copy),
            cancellationToken);
        if (created is null)
            return this.ApiProblem(StatusCodes.Status403Forbidden, PropertiesController.PlanLimitReachedCode, "PlanLimitReached");

        logger.LogInformation("Property {SourceId} duplicated as {PropertyId} by {UserId}", id, created.Id, userId);
        return CreatedAtAction(
            nameof(PropertiesController.GetById),
            "Properties",
            new { id = created.Id },
            PropertyResponse.From(created).WithGeneralDetails(created, null, await sheetActions.FindAgencyLateArrivalAsync(created, cancellationToken)));
    }

    [HttpPost("archive")]
    [ProducesResponseType(typeof(PropertyArchiveStatusResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PropertyArchiveStatusResponse>> Archive(Guid id, CancellationToken cancellationToken)
    {
        if (await AuthorizeAsync(id, cancellationToken) is { } denied)
            return denied;

        var property = await sheetActions.ArchiveAsync(id, cancellationToken);
        return Ok(new PropertyArchiveStatusResponse(property.ArchivedAt is not null, property.ArchivedAt));
    }

    [HttpPost("unarchive")]
    [ProducesResponseType(typeof(PropertyArchiveStatusResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PropertyArchiveStatusResponse>> Unarchive(Guid id, CancellationToken cancellationToken)
    {
        if (await AuthorizeAsync(id, cancellationToken) is { } denied)
            return denied;

        var property = await sheetActions.UnarchiveAsync(id, cancellationToken);
        return Ok(new PropertyArchiveStatusResponse(property.ArchivedAt is not null, property.ArchivedAt));
    }

    private async Task<ActionResult?> AuthorizeAsync(Guid id, CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null)
            return Unauthorized();

        var property = await propertyService.GetPropertyRecordAsync(id);
        if (property is null || property.OrgId != orgId.Value)
            return this.ApiProblem(StatusCodes.Status404NotFound, "property_not_found", "PropertyNotFound");

        return await hostAuthorizationService.IsAuthorizedAsync(User, HostResource.ForProperty(property), SharedPropertyOperations.Write)
            ? null
            : Forbid();
    }
}
