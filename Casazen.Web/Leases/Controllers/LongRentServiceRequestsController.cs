using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.ServiceRequests;
using Casazen.Core.ServiceRequests.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Validation;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs;
using Casazen.Web.DTOs.ServiceRequests;
using Casazen.Web.DTOs.Supplier;
using Casazen.Web.Infrastructure;
using Casazen.Web.ServiceRequests.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

/// <summary>
/// Service requests of long-term rentals (decision D2, SU-07): a request is for a property, never for a booking. Opened
/// explicitly in the long-rent context, which shares only the property core with short stays (LT-05): the class needs
/// <c>property.read</c> held in long-rent, the writes <c>property.write</c> held in long-rent, and each property is
/// authorized as a <see cref="HostResource"/> with <see cref="LongRentPropertyOperations"/> (org, permission,
/// ownership). Only what a landlord needs: find a supplier for the property, send the request, list the property's
/// requests (open or closed) and read one, mark a completed one paid. These endpoints reach only <see cref="ServiceRequestRentalContext.LongRent"/>
/// requests; the supplier side (take, complete, reject) is the same as for short stays (<c>api/service-requests</c>).
/// </summary>
[ApiController]
[Route("api/long-rent/service-requests")]
[Authorize(Policy = CasazenPolicies.LongRentPropertyRead)]
public class LongRentServiceRequestsController(
    IServiceRequestService serviceRequestService,
    ISupplierService supplierService,
    IComuneDirectory comuneDirectory,
    IAuthorizationService authorizationService,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    AppDbContext db,
    ISupplierPaymentService supplierPayments,
    IServiceDisputeService disputes) : ControllerBase
{
    /// <summary>
    /// The long-rent requests in the caller's scope, newest first; with <c>propertyId</c> only that property's (404 when
    /// it is not in the caller's org, 403 when the caller may not read it). <c>view=open</c> keeps the requests still to follow
    /// (new, taken, in progress, completed and waiting to be paid), <c>view=closed</c> the ones that are over (paid, rejected,
    /// cancelled), LR-08a; without it, or with any other value, every request. <c>status</c> narrows the same list further, and so does
    /// <c>leaseId</c> (LR-03c, the sheet of a contract): the requests made for that lease. It only narrows what the caller's scope already
    /// reaches, so a lease of another org gives an empty list (not a 404).
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(ServiceRequestListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ServiceRequestListResponse>> List(
        [FromQuery] Guid? propertyId,
        [FromQuery] string? status,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? view = null,
        [FromQuery] Guid? leaseId = null,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        // Enum.TryParse alone also accepts a numeric string with no declared member (e.g. "99"): filtering by it
        // would silently match nothing instead of leaving the filter unapplied like any other unknown value (PL-07).
        ServiceRequestStatus? statusFilter = null;
        if (EnumNames.TryParseDefined<ServiceRequestStatus>(status, out var parsed))
            statusFilter = parsed;

        ServiceRequestHostView? viewFilter = null;
        if (EnumNames.TryParseDefined<ServiceRequestHostView>(view, out var parsedView))
            viewFilter = parsedView;

        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        if (propertyId is { } id)
        {
            var (_, denied) = await AuthorizePropertyAsync(id, LongRentPropertyOperations.Read, cancellationToken);
            if (denied is not null) return denied;
        }

        var (items, total) = await serviceRequestService.ListForHostAsync(
            scope, ServiceRequestRentalContext.LongRent, statusFilter, propertyId, bookingId: null, page, pageSize, viewFilter, leaseId, cancellationToken);

        return Ok(new ServiceRequestListResponse
        {
            Items = await MapWithPaymentsAsync(scope.OrgId, items, cancellationToken),
            Total = total,
            Page = page,
            PageSize = pageSize,
        });
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ServiceRequestDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        var existing = await serviceRequestService.GetByIdForHostAsync(
            id, scope, ServiceRequestRentalContext.LongRent, cancellationToken);
        if (existing?.Property is null) return ServiceRequestsController.ServiceRequestNotFound(this);

        var resource = new HostResource(existing.OrgId, existing.Property.OwnerId, existing.PropertyId);
        if (!await authorizationService.IsAuthorizedAsync(User, resource, LongRentPropertyOperations.Read))
            return Forbid();

        return Ok((await MapWithPaymentsAsync(scope.OrgId, [existing], cancellationToken))[0]);
    }

    /// <summary>
    /// Active suppliers operating in the property's comune, optionally for one category code of
    /// <c>GET /api/service-categories</c> (422 <c>invalid_service_category</c> otherwise). Same answer as the
    /// short-rent <c>GET /api/suppliers?propertyId=</c>, authorized in the long-rent context.
    /// </summary>
    [HttpGet("suppliers")]
    [ProducesResponseType(typeof(PagedResultDto<SupplierPickerDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PagedResultDto<SupplierPickerDto>>> GetSuppliers(
        [FromQuery] Guid propertyId,
        [FromQuery] string? category,
        [FromServices] ISupplierMatchService matcher,
        CancellationToken cancellationToken)
    {
        var (property, denied) = await AuthorizePropertyAsync(propertyId, LongRentPropertyOperations.Read, cancellationToken);
        if (denied is not null) return denied;

        var (suppliers, hostOriginIds, distances) = await supplierService.GetActiveForPropertyAsync(property!.OrgId, propertyId, [property.Target], category, cancellationToken);

        var listed = await comuneDirectory.GetByIstatCodesAsync(
            suppliers.SelectMany(SupplierComuniView.LookupCodes), cancellationToken);

        var scores = await matcher.ScoresAsync(suppliers, ServiceRequestUrgency.Normal, cancellationToken);
        var items = SupplierPickerSearch.Apply(
            suppliers.Select(sp => SupplierPickerDto.From(sp, listed, [], null, hostOrigin: hostOriginIds?.Contains(sp.OrgId))), q: null, SupplierPickerSort.Recommended, services: null, scores, distances);
        return Ok(new PagedResultDto<SupplierPickerDto>
        {
            Items = items,
            TotalCount = items.Count,
            Page = 1,
            PageSize = items.Count,
        });
    }

    [HttpGet("work-proof")]
    [FeatureGate(FeatureFlags.ServiceWorkProof)]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(WorkProofTemplateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<WorkProofTemplateDto> WorkProofTemplate([FromQuery] string? category) =>
        WorkProofProfile.For(category) is { } profile ? Ok(WorkProofTemplateDto.From(profile)) : NotFound();

    /// <summary>
    /// Sends a long-rent request for the property to the supplier. A <c>bookingId</c> is refused (422
    /// <c>service_request_booking_not_allowed</c>): in long-term rental the request is for the property. A <c>leaseId</c> (LR-03c, asked from
    /// the sheet of a contract) ties it to that lease: 404 <c>lease_not_found</c> for a lease that is not the org's, 422
    /// <c>service_request_lease_mismatch</c> for one of another property; nothing of the tenant goes to the supplier. Same
    /// validation and errors as the short-rent <c>POST api/service-requests</c> otherwise (400, 404, 422, SU-10).
    /// </summary>
    [HttpPost]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> Create(
        [FromBody] CreateServiceRequestRequest request,
        [FromServices] IFeatureFlags features,
        CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        var userId = User.GetUserId();
        if (orgId is null || userId is null) return Unauthorized();

        if (request.PropertyId is not { } propertyId)
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "ServiceRequestPropertyRequired");

        var (_, denied) = await AuthorizePropertyAsync(propertyId, LongRentPropertyOperations.Write, cancellationToken);
        if (denied is not null) return denied;

        var created = await serviceRequestService.CreateAsync(
            new CreateServiceRequestCommand(
                orgId.Value,
                userId,
                propertyId,
                request.BookingId,
                request.SupplierOrgId,
                request.Category,
                request.Urgency,
                request.Notes,
                request.ChargeToGuest,
                ServiceRequestRentalContext.LongRent,
                request.ServiceListingId,
                request.ScheduledStartUtc,
                request.DurationMinutes,
                request.UseBackupSuppliers,
                request.LeaseId,
                ChecklistExtras: request.ChecklistExtras,
                Payer: features.IsEnabled(FeatureFlags.InterventionPayer) ? request.Payer : null),
            cancellationToken);

        var dto = (await MapWithPaymentsAsync(orgId.Value, [created], cancellationToken))[0];
        return Created($"/api/long-rent/service-requests/{created.Id}", dto);
    }

    /// <summary>
    /// The landlord cancels a long-rent request up to and including the work in progress (SP-04), with a reason (required, at
    /// most 500 characters); the supplier is told. <c>property.write</c> in long-rent on the request's property. The supplier
    /// cancels through <c>POST api/service-requests/{id}/cancel</c>, the same for both contexts. 422
    /// <c>service_request_invalid_transition</c> once the work is done, rejected, paid or cancelled; 404
    /// <c>service_request_not_found</c> outside the caller's scope or for a short-rent request; 409
    /// <c>service_request_state_changed</c> on a concurrent change.
    /// </summary>
    [HttpPost("{id:guid}/cancel")]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> Cancel(
        Guid id,
        [FromBody] CancelServiceRequestRequest request,
        CancellationToken cancellationToken) =>
        HostActionAsync(id, hostOrgId => serviceRequestService.CancelAsHostAsync(id, hostOrgId, request.Reason, cancellationToken), cancellationToken);

    [HttpPost("{id:guid}/remind")]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> Remind(Guid id, CancellationToken cancellationToken) =>
        HostActionAsync(id, hostOrgId => serviceRequestService.RemindAsync(id, hostOrgId, cancellationToken), cancellationToken);

    [HttpPost("{id:guid}/proposal/accept")]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> AcceptProposal(Guid id, CancellationToken cancellationToken) =>
        HostActionAsync(id, hostOrgId => serviceRequestService.AcceptProposalAsync(id, hostOrgId, cancellationToken), cancellationToken);

    [HttpPost("{id:guid}/proposal/reject")]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> RejectProposal(Guid id, CancellationToken cancellationToken) =>
        HostActionAsync(id, hostOrgId => serviceRequestService.RejectProposalAsync(id, hostOrgId, cancellationToken), cancellationToken);

    [HttpPost("{id:guid}/quote/accept")]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> AcceptQuote(
        Guid id,
        [FromBody] AnswerServiceRequestQuoteRequest request,
        CancellationToken cancellationToken) =>
        HostActionAsync(
            id, hostOrgId => serviceRequestService.AcceptQuoteAsync(id, hostOrgId, request.QuoteSentAt!.Value, cancellationToken), cancellationToken);

    [HttpPost("{id:guid}/quote/reject")]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> RejectQuote(
        Guid id,
        [FromBody] AnswerServiceRequestQuoteRequest request,
        CancellationToken cancellationToken) =>
        HostActionAsync(
            id, hostOrgId => serviceRequestService.RejectQuoteAsync(id, hostOrgId, request.QuoteSentAt!.Value, cancellationToken), cancellationToken);

    [HttpGet("{id:guid}/photos/{photoId:guid}")]
    [ProducesResponseType(typeof(FileStreamResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPhoto(Guid id, Guid photoId, CancellationToken cancellationToken)
    {
        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        var request = await serviceRequestService.GetByIdForHostAsync(id, scope, ServiceRequestRentalContext.LongRent, cancellationToken);
        return await ServiceRequestPhotoResults.ForAsync(this, serviceRequestService, request, photoId, cancellationToken);
    }

    private async Task<ActionResult<ServiceRequestDto>> HostActionAsync(
        Guid id,
        Func<Guid, Task<ServiceRequest>> action,
        CancellationToken cancellationToken)
    {
        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        var existing = await serviceRequestService.GetByIdForHostAsync(
            id, scope, ServiceRequestRentalContext.LongRent, cancellationToken);
        if (existing?.Property is null) return ServiceRequestsController.ServiceRequestNotFound(this);

        var resource = new HostResource(existing.OrgId, existing.Property.OwnerId, existing.PropertyId);
        if (!await authorizationService.IsAuthorizedAsync(User, resource, LongRentPropertyOperations.Write))
            return Forbid();

        return Ok(ServiceRequestsController.MapDto(await action(scope.OrgId)));
    }

    [HttpPost("{id:guid}/final-amount/confirm")]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> ConfirmFinalAmount(Guid id, CancellationToken cancellationToken) =>
        HostActionAsync(id, hostOrgId => serviceRequestService.ConfirmFinalAmountAsync(id, hostOrgId, cancellationToken), cancellationToken);

    /// <summary>
    /// The PaymentIntent the signed-in landlord confirms with the Stripe Payment Element to pay a long-rent request paid inside
    /// CasaZen, without the emailed link (SP-15a). Same rules and errors as the short-rent
    /// <c>POST api/service-requests/{id}/payment-session</c>; <c>property.write</c> in long-rent on the request's property.
    /// </summary>
    [HttpPost("{id:guid}/payment-session")]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(ServicePaymentSessionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ServicePaymentSessionDto>> CreatePaymentSession(Guid id, CancellationToken cancellationToken)
    {
        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        var existing = await serviceRequestService.GetByIdForHostAsync(
            id, scope, ServiceRequestRentalContext.LongRent, cancellationToken);
        if (existing?.Property is null) return ServiceRequestsController.ServiceRequestNotFound(this);

        var resource = new HostResource(existing.OrgId, existing.Property.OwnerId, existing.PropertyId);
        if (!await authorizationService.IsAuthorizedAsync(User, resource, LongRentPropertyOperations.Write))
            return Forbid();

        Response.Headers.CacheControl = "private, no-store";
        return Ok(ServicePaymentSessionDto.From(await supplierPayments.CreateHostSessionAsync(id, scope.OrgId, cancellationToken)));
    }

    /// <summary>
    /// The landlord marks a completed long-rent request as paid (manual flag, no Stripe transfer): <c>property.write</c>
    /// in long-rent on the request's property. A request outside the caller's scope, or a short-rent one, is 404
    /// <c>service_request_not_found</c>; one that is not completed is 422 <c>service_request_invalid_transition</c>; one paid
    /// inside CasaZen (<c>paymentMode: Online</c>, SP-15a) is 422 <c>service_request_online_payment</c>;
    /// 409 <c>service_request_state_changed</c> on a concurrent change (SU-10).
    /// </summary>
    [HttpPost("{id:guid}/mark-paid")]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> MarkPaid(Guid id, CancellationToken cancellationToken)
    {
        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        var existing = await serviceRequestService.GetByIdForHostAsync(
            id, scope, ServiceRequestRentalContext.LongRent, cancellationToken);
        if (existing?.Property is null) return ServiceRequestsController.ServiceRequestNotFound(this);

        var resource = new HostResource(existing.OrgId, existing.Property.OwnerId, existing.PropertyId);
        if (!await authorizationService.IsAuthorizedAsync(User, resource, LongRentPropertyOperations.Write))
            return Forbid();

        var updated = await serviceRequestService.MarkPaidAsync(id, scope.OrgId, cancellationToken);
        return Ok(ServiceRequestsController.MapDto(updated));
    }

    [HttpPost("{id:guid}/confirm-ok")]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> ConfirmOk(Guid id, CancellationToken cancellationToken)
    {
        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        var existing = await serviceRequestService.GetByIdForHostAsync(
            id, scope, ServiceRequestRentalContext.LongRent, cancellationToken);
        if (existing?.Property is null) return ServiceRequestsController.ServiceRequestNotFound(this);

        var resource = new HostResource(existing.OrgId, existing.Property.OwnerId, existing.PropertyId);
        if (!await authorizationService.IsAuthorizedAsync(User, resource, LongRentPropertyOperations.Write))
            return Forbid();

        var updated = await serviceRequestService.ConfirmOkAsHostAsync(id, scope.OrgId, cancellationToken);
        return Ok(ServiceRequestsController.MapDto(updated));
    }

    /// <summary>
    /// Who pays a long-rent intervention, as <c>PATCH api/service-requests/{id}/payer</c> (<c>Features:InterventionPayer</c>): <c>property.write</c>
    /// in long-rent on the request's property.
    /// </summary>
    [HttpPatch("{id:guid}/payer")]
    [FeatureGate(FeatureFlags.InterventionPayer)]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> SetPayer(
        Guid id,
        [FromBody] SetServiceRequestPayerRequest request,
        [FromServices] IServiceRequestInterventionActions interventions,
        CancellationToken cancellationToken) =>
        HostWriteAsync(id, hostOrgId => interventions.SetPayerAsync(id, hostOrgId, request.Payer!.Value, cancellationToken), cancellationToken);

    /// <summary>
    /// Sends a long-rent request nobody answered yet to another supplier, as <c>POST api/service-requests/{id}/reassign</c>
    /// (<c>Features:InterventionPayer</c>), with <c>property.write</c> in long-rent on the request's property.
    /// </summary>
    [HttpPost("{id:guid}/reassign")]
    [FeatureGate(FeatureFlags.InterventionPayer)]
    [Authorize(Policy = CasazenPolicies.LongRentPropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> Reassign(
        Guid id,
        [FromBody] ReassignServiceRequestRequest request,
        [FromServices] IServiceRequestInterventionActions interventions,
        CancellationToken cancellationToken)
    {
        if (User.GetUserId() is not { Length: > 0 } userId)
            return Task.FromResult<ActionResult<ServiceRequestDto>>(Unauthorized());

        return HostWriteAsync(
            id, hostOrgId => interventions.ReassignAsync(id, hostOrgId, request.SupplierOrgId, userId, cancellationToken), cancellationToken);
    }

    private async Task<ActionResult<ServiceRequestDto>> HostWriteAsync(
        Guid id, Func<Guid, Task<ServiceRequest>> action, CancellationToken cancellationToken)
    {
        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        var existing = await serviceRequestService.GetByIdForHostAsync(
            id, scope, ServiceRequestRentalContext.LongRent, cancellationToken);
        if (existing?.Property is null) return ServiceRequestsController.ServiceRequestNotFound(this);

        var resource = new HostResource(existing.OrgId, existing.Property.OwnerId, existing.PropertyId);
        if (!await authorizationService.IsAuthorizedAsync(User, resource, LongRentPropertyOperations.Write))
            return Forbid();

        var updated = await action(scope.OrgId);
        return Ok((await MapWithPaymentsAsync(scope.OrgId, [updated], cancellationToken))[0]);
    }

    private async Task<HostScope?> GetHostScopeAsync(CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        return orgId is null ? null : await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken);
    }

    private async Task<(PropertyRef? Property, ActionResult? Denied)> AuthorizePropertyAsync(
        Guid propertyId,
        HostOperationRequirement operation,
        CancellationToken cancellationToken)
    {
        var property = await db.Properties
            .AsNoTracking()
            .Where(p => p.Id == propertyId)
            .Select(p => new PropertyRef(p.OrgId, p.OwnerId,
                ComuneTarget.ForLocation(p.ComuneIstatCode, p.City, p.Latitude, p.Longitude, p.RegionCode, p.Country)))
            .FirstOrDefaultAsync(cancellationToken);

        if (property is null)
            return (null, this.ApiProblem(StatusCodes.Status404NotFound, "property_not_found", "PropertyNotFound"));

        var resource = new HostResource(property.OrgId, property.OwnerId, propertyId);
        return await authorizationService.IsAuthorizedAsync(User, resource, operation)
            ? (property, null)
            : (null, Forbid());
    }

    private sealed record PropertyRef(Guid OrgId, string OwnerId, ComuneTarget Target);

    private async Task<List<ServiceRequestDto>> MapWithPaymentsAsync(
        Guid hostOrgId, IReadOnlyList<ServiceRequest> requests, CancellationToken cancellationToken)
    {
        var items = await ServiceRequestsController.MapForHostAsync(serviceRequestService, hostOrgId, requests, cancellationToken);
        var ids = items.Where(item => item.PaymentMode == nameof(ServiceRequestPaymentMode.Online)).Select(item => item.Id).ToArray();
        if (ids.Length == 0)
            return items;

        var payments = await SupplierPaymentReadModels.HostStatesAsync(db, hostOrgId, ids, cancellationToken);
        foreach (var item in items)
        {
            if (!payments.TryGetValue(item.Id, out var payment))
                continue;
            item.PaymentStatus = payment.Status.ToString();
            item.PaymentAmountCents = payment.AmountCents;
            item.PaymentRefundedCents = payment.RefundedCents;
            item.PaymentGuaranteeCents = payment.GuaranteeCents;
            item.ReleaseAtUtc = payment.ReleaseAt;
            item.ServiceInvoiceNumber = ServiceBilling.Read(payment.BillingJson)?.Sale.Number;
        }

        await ServiceDisputeBadgeDto.AttachAsync(items, found => disputes.FindBadgesForHostAsync(found, hostOrgId, cancellationToken));
        return items;
    }
}
