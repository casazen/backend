using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.Supplier;
using Casazen.Web.Infrastructure;
using Casazen.Web.ServiceRequests.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/suppliers/{supplierOrgId:guid}/services")]
[Authorize(Policy = CasazenPolicies.PropertyRead)]
public class HostSupplierCatalogController(
    IHostSupplierCatalogService catalog,
    IHostResourceLookup hostResources,
    IAuthorizationService authorizationService,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    IFeatureFlags features) : ControllerBase
{
    /// <summary>
    /// The <c>Active</c> services of the supplier in its catalog order, with the price a request for each starts with. <c>propertyId</c>
    /// is required (400 <c>validation_error</c> without it, 404 <c>property_not_found</c> outside the caller's org, 403 for a property the
    /// caller may not read) unless <c>Features:ServiceRequestWithoutProperty</c> is on: then, without it, the caller must reach the whole
    /// org (403 otherwise) and the comune is not checked; <c>category</c> narrows the list to a code of <c>GET api/service-categories</c> (422
    /// <c>invalid_service_category</c> otherwise). 404 <c>supplier_not_found</c>; 422 <c>service_request_supplier_inactive</c> or
    /// <c>service_request_supplier_outside_comune</c>. No public text, photo, supplement or slug of the service comes out.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(HostSupplierServicesResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<HostSupplierServicesResponse>> ListServices(
        Guid supplierOrgId,
        [FromQuery] Guid? propertyId,
        [FromQuery] string? category,
        CancellationToken cancellationToken)
    {
        var (failure, hostOrgId) = await AuthorizeAsync(propertyId, cancellationToken);
        if (failure is not null)
            return failure;

        var services = await catalog.ListServicesAsync(hostOrgId, propertyId, supplierOrgId, category, cancellationToken);
        return Ok(new HostSupplierServicesResponse { Items = services.Select(HostSupplierServiceDto.From).ToList() });
    }

    /// <summary>
    /// The free slots of a service of the supplier, for the property: the planner's slots (hours, time off, closed days, notice, daily
    /// maximum, buffer, what is already booked) that the creation of a request accepts for the service, from <c>date</c> (<c>yyyy-MM-dd</c>,
    /// Europe/Rome; never before today, today when missing) for 14 days at most, cut at the supplier's horizon. A first day past the horizon,
    /// or a service without a duration, is an empty list. A slot can be taken by someone else before the request is sent: 409
    /// <c>supplier_slot_unavailable</c> on the <c>POST</c>. Rate limited per person. Same errors as <see cref="ListServices"/>, and 404
    /// <c>supplier_service_not_found</c> for a service that is not the supplier's, 422 <c>service_request_service_unavailable</c> for one that
    /// is not published.
    /// </summary>
    [HttpGet("{serviceId:guid}/slots")]
    [EnableRateLimiting(RateLimitPolicies.HostSupplierSlots)]
    [ProducesResponseType(typeof(HostSupplierSlotsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<HostSupplierSlotsResponse>> GetSlots(
        Guid supplierOrgId,
        Guid serviceId,
        [FromQuery] Guid? propertyId,
        [FromQuery] DateOnly? date,
        CancellationToken cancellationToken)
    {
        var (failure, hostOrgId) = await AuthorizeAsync(propertyId, cancellationToken);
        if (failure is not null)
            return failure;

        var slots = await catalog.GetSlotsAsync(hostOrgId, propertyId, supplierOrgId, serviceId, date, cancellationToken);
        return Ok(HostSupplierSlotsResponse.Of(slots));
    }

    private async Task<(ActionResult? Failure, Guid OrgId)> AuthorizeAsync(Guid? propertyId, CancellationToken cancellationToken)
    {
        if (propertyId == Guid.Empty)
        {
            return (this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "ServiceRequestPropertyRequired"), Guid.Empty);
        }

        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null)
            return (Unauthorized(), Guid.Empty);

        if (propertyId is not { } id)
        {
            var denied = await HostServiceRequestAccess.AuthorizeWithoutPropertyAsync(
                this, features, hostScopeResolver, authorizationService, orgId.Value, PropertyOperations.Read, cancellationToken);
            return (denied, denied is null ? orgId.Value : Guid.Empty);
        }

        var property = await hostResources.ForPropertyAsync(id, cancellationToken);
        if (property is null)
            return (this.ApiProblem(StatusCodes.Status404NotFound, "property_not_found", "PropertyNotFound"), Guid.Empty);

        return await authorizationService.IsAuthorizedAsync(User, property, PropertyOperations.Read)
            ? (null, orgId.Value)
            : (Forbid(), Guid.Empty);
    }
}
