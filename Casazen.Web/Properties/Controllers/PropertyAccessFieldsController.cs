using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Authorization.Support;
using Casazen.Web.Infrastructure;
using Casazen.Web.Properties.DTOs;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Properties.Controllers;

[ApiController]
[Route("api/properties/{propertyId:guid}/access-fields")]
[Authorize(Policy = CasazenPolicies.PropertyRead)]
[FeatureGate(FeatureFlags.PropertyAccessFields)]
[PrivateAnswer]
public sealed class PropertyAccessFieldsController(
    IHostResourceLookup resources,
    IAuthorizationService authorization,
    IPropertyAccessFieldService fields,
    IStringLocalizer<SharedResources> t) : ControllerBase
{
    private const string LegacyLabelKey = "AccessFieldLegacyLabel";

    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<PropertyAccessFieldDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List(Guid propertyId, CancellationToken ct)
    {
        var check = await this.PropertyAsync(resources, authorization, propertyId, PropertyOperations.Read, ct);
        if (check.Denied is not null) return check.Denied;
        var list = await fields.ListAsync(check.Resource!.OrgId, propertyId, ct);
        return Ok(list.Select(f => PropertyAccessFieldDto.From(f, t[LegacyLabelKey].Value)).ToList());
    }

    [HttpGet("placeholders")]
    [ProducesResponseType(typeof(IReadOnlyList<AccessFieldPlaceholderDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Placeholders(Guid propertyId, CancellationToken ct)
    {
        var check = await this.PropertyAsync(resources, authorization, propertyId, PropertyOperations.Read, ct);
        if (check.Denied is not null) return check.Denied;
        var list = await fields.PlaceholdersAsync(check.Resource!.OrgId, propertyId, ct);
        return Ok(list.Select(p => new AccessFieldPlaceholderDto(p.Placeholder, p.Label.Length == 0 ? t[LegacyLabelKey].Value : p.Label, p.Secret)).ToList());
    }

    [HttpPost]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(typeof(PropertyAccessFieldDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create(Guid propertyId, [FromBody] PropertyAccessFieldRequest request, CancellationToken ct)
    {
        var check = await this.PropertyAsync(resources, authorization, propertyId, PropertyOperations.Write, ct);
        if (check.Denied is not null) return check.Denied;
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        var created = await fields.CreateAsync(check.Resource!.OrgId, propertyId, request.ToCommand(), User.GetUserId() ?? string.Empty, ct);
        return StatusCode(StatusCodes.Status201Created, PropertyAccessFieldDto.From(created, t[LegacyLabelKey].Value));
    }

    [HttpPut("{fieldId:guid}")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(typeof(PropertyAccessFieldDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Update(Guid propertyId, Guid fieldId, [FromBody] PropertyAccessFieldRequest request, CancellationToken ct)
    {
        var check = await this.PropertyAsync(resources, authorization, propertyId, PropertyOperations.Write, ct);
        if (check.Denied is not null) return check.Denied;
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        var updated = await fields.UpdateAsync(check.Resource!.OrgId, propertyId, fieldId, request.ToCommand(), User.GetUserId() ?? string.Empty, ct);
        return Ok(PropertyAccessFieldDto.From(updated, t[LegacyLabelKey].Value));
    }

    [HttpDelete("{fieldId:guid}")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid propertyId, Guid fieldId, CancellationToken ct)
    {
        var check = await this.PropertyAsync(resources, authorization, propertyId, PropertyOperations.Write, ct);
        if (check.Denied is not null) return check.Denied;
        await fields.DeleteAsync(check.Resource!.OrgId, propertyId, fieldId, ct);
        return NoContent();
    }
}
