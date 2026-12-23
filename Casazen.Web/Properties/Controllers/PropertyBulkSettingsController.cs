using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Authorization.Support;
using Casazen.Web.Infrastructure;
using Casazen.Web.Properties.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Properties.Controllers;

[ApiController]
[Route("api/properties/bulk-settings")]
[Authorize(Policy = CasazenPolicies.PropertyWrite)]
[FeatureGate(FeatureFlags.PropertyStartingValues)]
[PrivateAnswer]
public sealed class PropertyBulkSettingsController(
    IOrgContextResolver orgs,
    IHostScopeResolver scopes,
    IAuthorizationService authorization,
    IPropertyBulkSettingsService bulk,
    ILogger<PropertyBulkSettingsController> logger) : ControllerBase
{
    [HttpPost("preview")]
    [ProducesResponseType(typeof(PropertyBulkResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> Preview([FromBody] PropertyBulkSettingsRequest request, CancellationToken ct) =>
        await WritableAsync(request, ct) is { } properties
            ? Ok(await bulk.PreviewAsync(properties, request.Field, request.Value, ct))
            : PropertyNotFound();

    [HttpPost("apply")]
    [ProducesResponseType(typeof(PropertyBulkResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> Apply([FromBody] PropertyBulkSettingsRequest request, CancellationToken ct)
    {
        if (await WritableAsync(request, ct) is not { } properties)
            return PropertyNotFound();

        var result = await bulk.ApplyAsync(properties, request.Field, request.Value, ct);
        logger.LogInformation(
            "User {UserId} changed {Field} on {Changed} of {Total} properties: {PropertyIds}",
            User.GetUserId(), result.Field, result.ChangedCount, result.Items.Count, result.Items.Where(i => i.Changes).Select(i => i.PropertyId));
        return Ok(result);
    }

    // One property out of reach answers for the whole request as if none existed: which one it is would tell the caller something about it.
    private async Task<IReadOnlyList<Property>?> WritableAsync(PropertyBulkSettingsRequest request, CancellationToken ct)
    {
        if (await this.HostScopeAsync(orgs, scopes, ct) is not { } scope)
            return null;

        var properties = await bulk.FindAsync(scope, request.PropertyIds ?? [], ct);
        foreach (var property in properties)
        {
            if (!(await authorization.AuthorizeAsync(User, HostResource.ForProperty(property), PropertyOperations.Write)).Succeeded)
                return null;
        }

        return properties;
    }

    private ObjectResult PropertyNotFound() => this.ApiProblem(StatusCodes.Status404NotFound, "property_not_found", "PropertyNotFound");
}
