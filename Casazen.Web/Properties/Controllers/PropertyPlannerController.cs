using Casazen.Core.Authorization;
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
[Route("api")]
[PrivateAnswer]
public sealed class PropertyPlannerController(
    IOrgContextResolver orgs,
    IHostScopeResolver scopes,
    IHostResourceLookup resources,
    IAuthorizationService authorization,
    IPropertyGroupService groups,
    IPropertyCompletenessService completeness) : ControllerBase
{
    [HttpGet("property-groups")]
    [Authorize(Policy = CasazenPolicies.PropertyRead)]
    [FeatureGate(FeatureFlags.PlannerCompact)]
    public async Task<IActionResult> ListGroups(CancellationToken ct) =>
        await this.HostScopeAsync(orgs, scopes, ct) is { } scope ? Ok(await groups.ListAsync(scope, ct)) : NotFound();

    [HttpPost("property-groups")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [FeatureGate(FeatureFlags.PlannerCompact)]
    public async Task<IActionResult> CreateGroup([FromBody] PropertyGroupRequest request, CancellationToken ct)
    {
        if (await OrgWideWriterAsync(ct) is not { } orgId) return Forbid();
        var group = await groups.CreateAsync(orgId, request.ToCommand(), ct);
        return StatusCode(StatusCodes.Status201Created, group);
    }

    [HttpPut("property-groups/{groupId:guid}")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [FeatureGate(FeatureFlags.PlannerCompact)]
    public async Task<IActionResult> UpdateGroup(Guid groupId, [FromBody] PropertyGroupRequest request, CancellationToken ct) =>
        await OrgWideWriterAsync(ct) is { } orgId ? Ok(await groups.UpdateAsync(orgId, groupId, request.ToCommand(), ct)) : Forbid();

    [HttpDelete("property-groups/{groupId:guid}")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [FeatureGate(FeatureFlags.PlannerCompact)]
    public async Task<IActionResult> DeleteGroup(Guid groupId, CancellationToken ct)
    {
        if (await OrgWideWriterAsync(ct) is not { } orgId) return Forbid();
        await groups.DeleteAsync(orgId, groupId, ct);
        return NoContent();
    }

    [HttpPut("properties/{propertyId:guid}/planner-identity")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [FeatureGate(FeatureFlags.PlannerCompact)]
    public async Task<IActionResult> SetPlannerIdentity(Guid propertyId, [FromBody] PropertyPlannerIdentityRequest request, CancellationToken ct)
    {
        var check = await this.PropertyAsync(resources, authorization, propertyId, PropertyOperations.Write, ct);
        if (check.Denied is not null) return check.Denied;
        return Ok(await groups.SetPlannerIdentityAsync(check.Resource!.OrgId, propertyId, request.ToCommand(), ct));
    }

    [HttpGet("properties/{propertyId:guid}/completeness")]
    [Authorize(Policy = CasazenPolicies.PropertyRead)]
    [FeatureGate(FeatureFlags.UnifiedNavigation)]
    public async Task<IActionResult> GetCompleteness(Guid propertyId, CancellationToken ct)
    {
        var check = await this.PropertyAsync(resources, authorization, propertyId, PropertyOperations.Read, ct);
        if (check.Denied is not null) return check.Denied;
        var report = await completeness.GetAsync(check.Resource!.OrgId, propertyId, ct);
        return report is null
            ? this.ApiProblem(StatusCodes.Status404NotFound, "property_not_found", "PropertyNotFound")
            : Ok(PropertyCompletenessDto.From(report));
    }

    // Groups are shared by the whole org: only a caller who reaches every property may change them.
    private async Task<Guid?> OrgWideWriterAsync(CancellationToken ct) =>
        await this.HostScopeAsync(orgs, scopes, ct) is { } scope && scope.IsOrgWide ? scope.OrgId : null;
}
