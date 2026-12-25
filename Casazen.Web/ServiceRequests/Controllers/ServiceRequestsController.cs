using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.ServiceRequests;
using Casazen.Core.ServiceRequests.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Validation;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.ServiceRequests;
using Casazen.Web.DTOs.Supplier;
using Casazen.Web.Infrastructure;
using Casazen.Web.ServiceRequests.DTOs;
using Casazen.Web.ServiceRequests.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Casazen.Web.Controllers;

/// <summary>
/// Service requests (TN-3). Host side, short-rent context: <c>property.read</c> to read, <c>servicerequest.write</c> to create or
/// mark paid (AM-03: it used to be <c>property.write</c>, which the collaborator does not have), then the
/// property is authorized as a <see cref="HostResource"/> (org, permission, ownership). Supplier side:
/// <see cref="CasazenPolicies.Supplier"/> plus the linked supplier org. <c>GET</c> list and detail serve both sides and
/// evaluate the policy of the branch they take.
/// </summary>
/// <remarks>
/// Decision D2 (SU-07): the host side here is the short-rent one, where a request is for the property and, when the host names one,
/// a stay of it (<c>bookingId</c> of the property, optional since SR-08a), and the host endpoints reach only
/// <see cref="ServiceRequestRentalContext.ShortRent"/> requests. Web and app list them the same way: <c>?bookingId=</c> for a stay, <c>?propertyId=</c> for a property.
/// Long-rent requests (per property) live in <see cref="LongRentServiceRequestsController"/>.
/// </remarks>
[ApiController]
[Route("api/service-requests")]
[Authorize(Policy = CasazenPolicies.Authenticated)]
public class ServiceRequestsController(
    IServiceRequestService serviceRequestService,
    ISupplierMatchService supplierMatchService,
    IHostResourceLookup hostResources,
    IAuthorizationService authorizationService,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    ISupplierOrgContextResolver supplierOrgContextResolver,
    ISupplierPaymentService supplierPayments,
    IHostServiceRequestReader hostReader,
    IServiceDisputeService disputes,
    IFeatureFlags features) : ControllerBase
{
    [HttpGet("work-proof")]
    [FeatureGate(FeatureFlags.ServiceWorkProof)]
    [Authorize(Policy = CasazenPolicies.ServiceRequestWrite)]
    [ProducesResponseType(typeof(WorkProofTemplateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<WorkProofTemplateDto> WorkProofTemplate([FromQuery] string? category)
    {
        if (WorkProofProfile.For(category) is not { } profile)
            return NotFound();

        return Ok(WorkProofTemplateDto.From(profile));
    }

    /// <summary>
    /// AI-assisted supplier match (D11: behind <see cref="FeatureFlags.AiSupplierDiscovery"/>, off by default, 404 while
    /// off). Rate limited per user and org; the category must be one of <see cref="ServiceCategories.All"/>; the host's
    /// notes are not accepted. The manual request (<c>POST api/service-requests</c>) does not depend on it.
    /// </summary>
    [HttpPost("match-supplier")]
    [FeatureGate(FeatureFlags.AiSupplierDiscovery)]
    [Authorize(Policy = CasazenPolicies.ServiceRequestWrite)]
    [AiRateLimit]
    [ProducesResponseType(typeof(SupplierMatchResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<SupplierMatchResponse>> MatchSupplier(
        [FromBody] MatchSupplierRequest request,
        CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        if (orgId is null) return Unauthorized();

        if (await AuthorizeTargetAsync(request.PropertyId, orgId.Value, ServiceRequestOperations.Write, cancellationToken) is { } denied)
            return denied;

        var result = await supplierMatchService.MatchAsync(
            orgId.Value,
            request.PropertyId,
            request.Category,
            request.Urgency,
            cancellationToken);
        return Ok(MapMatchResult(result));
    }

    [HttpPost]
    [Authorize(Policy = CasazenPolicies.ServiceRequestWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> Create(
        [FromBody] CreateServiceRequestRequest request,
        CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        var userId = User.GetUserId();
        if (orgId is null || userId is null) return Unauthorized();

        var kind = request.Kind ?? ServiceRequestKind.Standard;
        if (kind == ServiceRequestKind.Custom)
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "ValidationError");

        if (kind == ServiceRequestKind.Quote && !features.IsEnabled(FeatureFlags.MarketplaceQuoteRequest))
            return NotFound();

        if (await AuthorizeTargetAsync(request.PropertyId, orgId.Value, ServiceRequestOperations.Write, cancellationToken) is { } denied)
            return denied;

        var created = await serviceRequestService.CreateAsync(
            new CreateServiceRequestCommand(
                orgId.Value,
                userId,
                request.PropertyId,
                request.BookingId,
                request.SupplierOrgId,
                request.Category,
                request.Urgency,
                request.Notes,
                request.ChargeToGuest,
                ServiceRequestRentalContext.ShortRent,
                request.ServiceListingId,
                request.ScheduledStartUtc,
                request.DurationMinutes,
                request.UseBackupSuppliers,
                ChecklistExtras: request.ChecklistExtras,
                Location: request.Location,
                Kind: kind,
                Payer: features.IsEnabled(FeatureFlags.InterventionPayer) ? request.Payer : null),
            cancellationToken);

        var dto = await HostDtoAsync(created, orgId.Value, cancellationToken);
        dto.ScheduleDefaulted = request.ScheduledStartUtc is null;
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, dto);
    }

    /// <summary>
    /// Host list of short-rent requests (<c>property.read</c>), or the supplier inbox with <c>view=supplier</c>
    /// (<see cref="CasazenPolicies.Supplier"/>). <c>bookingId</c> lists one stay's requests, <c>propertyId</c> a
    /// property's (every stay, plus the older requests not traced to a stay): a booking or property that is not in the
    /// caller's org is 404, one the caller may not read is 403.
    /// <para>
    /// SR-08a, all optional and only for the host: <c>view</c> is a chip, <c>all</c> (default), <c>pending</c> (waiting for the
    /// supplier), <c>active</c> (taken or in progress), <c>topay</c> (finished), <c>done</c> (paid, refused or cancelled) or
    /// <c>needsaction</c> (asks something of the host, the definition of the Home); <c>supplierOrgId</c> and <c>category</c> (a code
    /// of <c>GET api/service-categories</c>) narrow the list; <c>from</c> and <c>to</c> (<c>yyyy-MM-dd</c>, Europe/Rome days, both
    /// included) keep the requests whose day of work (the scheduled time, else the day of the request) is in the range; <c>q</c> (2 to
    /// 60 characters) looks in the name of the property, the supplier, the service and the category; <c>sort</c> is
    /// <c>scheduled</c>, <c>created</c> or <c>status</c>, then <c>:asc</c> or <c>:desc</c> (newest first when missing).
    /// Each request also says the city of the property, its stay, the contact of the supplier once it took the request, and what the
    /// host can do about it (<c>hostAction</c>, <c>availableActions</c>). 400 <c>service_request_list_invalid_view</c>,
    /// <c>…_invalid_sort</c>, <c>…_invalid_range</c>, <c>…_invalid_text</c> and <c>…_invalid_category</c>.
    /// </para>
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(ServiceRequestListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ServiceRequestListResponse>> List(
        [FromQuery] string? status,
        [FromQuery] Guid? propertyId,
        [FromQuery] Guid? bookingId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? view = null,
        [FromQuery(Name = "supplierOrgId")] Guid? supplierFilter = null,
        [FromQuery] string? category = null,
        [FromQuery(Name = "from")] DateOnly? fromDay = null,
        [FromQuery(Name = "to")] DateOnly? toDay = null,
        [FromQuery] string? q = null,
        [FromQuery] string? sort = null,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        // Enum.TryParse alone also accepts a numeric string with no declared member (e.g. "99"): filtering by it
        // would silently match nothing instead of leaving the filter unapplied like any other unknown value (PL-07).
        ServiceRequestStatus? statusFilter = null;
        if (EnumNames.TryParseDefined<ServiceRequestStatus>(status, out var parsed))
            statusFilter = parsed;

        if (string.Equals(view, "supplier", StringComparison.OrdinalIgnoreCase))
        {
            if (!await SatisfiesAsync(CasazenPolicies.Supplier))
                return Forbid();

            var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
            if (supplierOrgId is null) return NotFound();

            var openOnly = string.Equals(status, "open", StringComparison.OrdinalIgnoreCase);
            var (items, total) = await serviceRequestService.ListForSupplierAsync(
                supplierOrgId.Value, openOnly, page, pageSize, cancellationToken);

            var supplierItems = items.Select(MapDtoForSupplier).ToList();
            await ServiceDisputeBadgeDto.AttachAsync(
                supplierItems, ids => disputes.FindBadgesForSupplierAsync(ids, supplierOrgId.Value, cancellationToken));

            return Ok(new ServiceRequestListResponse
            {
                Items = supplierItems,
                Total = total,
                Page = page,
                PageSize = pageSize,
            });
        }

        if (!await SatisfiesAsync(CasazenPolicies.PropertyRead))
            return Forbid();

        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        if (await AuthorizeListFiltersAsync(propertyId, bookingId, cancellationToken) is { } denied)
            return denied;

        if (TryReadHostFilters(
                view, statusFilter, propertyId, bookingId, supplierFilter, category, fromDay, toDay, q, sort, out var filters)
            is { } invalid)
            return invalid;

        var result = await hostReader.ListAsync(scope, filters with { Page = page, PageSize = pageSize }, cancellationToken);

        var listed = result.Items.Select(r => (Request: r, Dto: MapDto(r, result.Extras.GetValueOrDefault(r.Id)))).ToList();
        await AttachGroupsAsync(serviceRequestService, scope.OrgId, listed, cancellationToken);
        await ServiceDisputeBadgeDto.AttachAsync(
            listed.Select(item => item.Dto).ToList(), ids => disputes.FindBadgesForHostAsync(ids, scope.OrgId, cancellationToken));

        return Ok(new ServiceRequestListResponse
        {
            Items = listed.Select(item => item.Dto).ToList(),
            Total = result.Total,
            Page = result.Page,
            PageSize = result.PageSize,
        });
    }

    [HttpGet("counts")]
    [Authorize(Policy = CasazenPolicies.PropertyRead)]
    [ProducesResponseType(typeof(ServiceRequestCountsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ServiceRequestCountsDto>> Counts(
        [FromQuery] string? status,
        [FromQuery] Guid? propertyId,
        [FromQuery] Guid? bookingId,
        [FromQuery(Name = "supplierOrgId")] Guid? supplierFilter = null,
        [FromQuery] string? category = null,
        [FromQuery(Name = "from")] DateOnly? fromDay = null,
        [FromQuery(Name = "to")] DateOnly? toDay = null,
        [FromQuery] string? q = null,
        CancellationToken cancellationToken = default)
    {
        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        if (await AuthorizeListFiltersAsync(propertyId, bookingId, cancellationToken) is { } denied)
            return denied;

        ServiceRequestStatus? statusFilter = null;
        if (EnumNames.TryParseDefined<ServiceRequestStatus>(status, out var parsed))
            statusFilter = parsed;

        if (TryReadHostFilters(
                null, statusFilter, propertyId, bookingId, supplierFilter, category, fromDay, toDay, q, null, out var filters)
            is { } invalid)
            return invalid;

        var counts = ServiceRequestCountsDto.From(await hostReader.CountAsync(scope, filters, cancellationToken));
        if (counts.OpenCount > 0)
            counts.OpenTotals = await hostReader.OpenTotalsAsync(scope, filters, cancellationToken) ?? [];
        return Ok(counts);
    }

    private ObjectResult? TryReadHostFilters(
        string? view,
        ServiceRequestStatus? status,
        Guid? propertyId,
        Guid? bookingId,
        Guid? supplierOrgId,
        string? category,
        DateOnly? fromDay,
        DateOnly? toDay,
        string? q,
        string? sort,
        out HostServiceRequestQuery filters)
    {
        filters = new HostServiceRequestQuery();

        if (!HostServiceRequestListRules.TryParseView(view, out var chip))
            return this.ApiProblem(StatusCodes.Status400BadRequest, HostServiceRequestListErrors.InvalidViewCode, "ServiceRequestListInvalidView");

        if (!HostServiceRequestListRules.TryParseSort(sort, out var order))
            return this.ApiProblem(StatusCodes.Status400BadRequest, HostServiceRequestListErrors.InvalidSortCode, "ServiceRequestListInvalidSort");

        if (fromDay is { } first && toDay is { } last && first > last)
            return this.ApiProblem(StatusCodes.Status400BadRequest, HostServiceRequestListErrors.InvalidRangeCode, "ServiceRequestListInvalidRange");

        if (!HostServiceRequestListRules.TryNormalizeText(q, out var text))
            return this.ApiProblem(StatusCodes.Status400BadRequest, HostServiceRequestListErrors.InvalidTextCode, "ServiceRequestListInvalidText");

        var categoryCode = ServiceCategories.Normalize(category);
        if (categoryCode is not null && !ServiceCategories.IsKnown(categoryCode))
            return this.ApiProblem(StatusCodes.Status400BadRequest, HostServiceRequestListErrors.InvalidCategoryCode, "ServiceRequestListInvalidCategory");

        filters = new HostServiceRequestQuery(chip, status, propertyId, bookingId, supplierOrgId, categoryCode, fromDay, toDay, text, order);
        return null;
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ServiceRequestDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var isSupplier = await SatisfiesAsync(CasazenPolicies.Supplier);
        if (isSupplier)
        {
            var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
            if (supplierOrgId is not null)
            {
                var supplierRequest = await serviceRequestService.GetByIdForSupplierAsync(id, supplierOrgId.Value, cancellationToken);
                if (supplierRequest is not null)
                    return Ok(MapDtoForSupplier(supplierRequest));
            }
        }

        if (!await SatisfiesAsync(CasazenPolicies.PropertyRead))
            return isSupplier ? ServiceRequestNotFound() : Forbid();

        if (CommercialAccessFilter.Denied(HttpContext, "operations") is { } denied)
            return denied;

        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        var hostRequest = await serviceRequestService.GetByIdForHostAsync(
            id, scope, ServiceRequestRentalContext.ShortRent, cancellationToken);
        if (hostRequest is null) return ServiceRequestNotFound();

        return Ok(await HostDtoAsync(hostRequest, scope.OrgId, cancellationToken));
    }

    /// <summary>
    /// Supplier transitions (<see cref="CasazenPolicies.Supplier"/>, linked supplier org), following
    /// <see cref="Casazen.Core.Suppliers.ServiceRequestStateMachine"/>: 404 <c>service_request_not_found</c>, 403 for a
    /// request sent to another supplier, 422 <c>service_request_invalid_transition</c> from a status that does not allow
    /// it, 409 <c>service_request_state_changed</c> when a concurrent operation changed the request first (A4-19).
    /// </summary>
    [HttpPost("{id:guid}/take")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    [SupplierDelegable]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> Take(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] TakeServiceRequestRequest? request,
        [FromServices] Casazen.Web.Suppliers.Support.ISupplierDelegationContext delegation,
        [FromServices] Casazen.Core.Suppliers.Contracts.ISupplierDelegationService delegationService,
        CancellationToken cancellationToken)
    {
        var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        var userId = User.GetUserId();
        if (supplierOrgId is null || userId is null) return NotFound();

        // An agency admin takes a job for the supplier only when the agency asked for it.
        if (delegation.Grant is { } grant && !(await delegationService.AgencyRequestIdsAsync(grant, [id], cancellationToken)).Contains(id))
            return this.ApiProblem(StatusCodes.Status403Forbidden, Casazen.Core.Suppliers.SupplierDelegation.NotAgencyRequestCode,
                "SupplierDelegationNotAgencyRequest");

        var command = request is null
            ? null
            : new TakeServiceRequestCommand(request.ScheduledStartUtc, request.ScheduledEndUtc, request.QuotedAmountCents);
        var updated = await serviceRequestService.TakeAsync(id, supplierOrgId.Value, userId, command, cancellationToken);
        return Ok(MapDtoForSupplier(updated));
    }

    /// <summary>
    /// A backup supplier says it would take the job if the primary supplier does not (SP-BKP, the pre-approval): the request stays
    /// <c>Richiesto</c> and holds no slot of the supplier's agenda; if the primary does not take the job in its window, the earliest backup to
    /// accept has it. Accepting twice is not an error. 422 <c>service_request_not_a_waiting_backup</c> for a request that is not a backup
    /// waiting for the primary; 422 <c>service_request_backup_already_active</c> in the second window (take the job instead); 409
    /// <c>supplier_slot_unavailable</c> when its time is no longer free; 409 <c>service_request_state_changed</c> when the group closed
    /// meanwhile. Not behind the feature flag: a group that exists is followed to the end.
    /// </summary>
    [HttpPost("{id:guid}/accept-as-backup")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> AcceptAsBackup(Guid id, CancellationToken cancellationToken)
    {
        var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        var userId = User.GetUserId();
        if (supplierOrgId is null || userId is null) return NotFound();

        var updated = await serviceRequestService.AcceptAsBackupAsync(id, supplierOrgId.Value, userId, cancellationToken);
        return Ok(MapDtoForSupplier(updated));
    }

    /// <summary>
    /// The supplier starts the work on a request it took (<c>PresoInCarico → InCorso</c>, SP-04); the host is told. Same errors as
    /// <see cref="Take"/>; 422 <c>service_request_invalid_transition</c> unless the request is taken and not started.
    /// </summary>
    [HttpPost("{id:guid}/start")]
    [SupplierDelegable(AgencyRequest = true)]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> Start(Guid id, CancellationToken cancellationToken)
    {
        var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        if (supplierOrgId is null) return NotFound();

        var updated = await serviceRequestService.StartAsync(id, supplierOrgId.Value, cancellationToken);
        return Ok(MapDtoForSupplier(updated));
    }

    /// <summary>
    /// Complete a funded job from its scheduled end. A report in <c>notes</c> needs at least 10 letters or digits
    /// (1000 characters maximum). When <c>allowsPhotoInsteadOfReport</c> is true, a private work photo uploaded
    /// via <c>POST {id}/photos</c> from the scheduled start also qualifies. The total must match the captured amount.
    /// 409 <c>service_payment_required</c> until the verified payment is held. 422 <c>service_request_too_early</c>,
    /// <c>service_request_report_required</c> or <c>service_request_evidence_required</c> on a missing prerequisite.
    /// </summary>
    [HttpPost("{id:guid}/complete")]
    [SupplierDelegable(AgencyRequest = true)]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> Complete(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CompleteServiceRequestRequest? request,
        CancellationToken cancellationToken)
    {
        var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        if (supplierOrgId is null) return NotFound();

        var command = request is null
            ? null
            : new CompleteServiceRequestCommand(
                request.Notes,
                request.FinalAmountCents,
                request.Extras?.Select(extra => new ServiceRequestExtra(extra.Label, extra.AmountCents)).ToList());
        var updated = await serviceRequestService.CompleteAsync(id, supplierOrgId.Value, command, cancellationToken);
        return Ok(MapDtoForSupplier(updated));
    }

    [HttpPost("{id:guid}/photos")]
    [SupplierDelegable(AgencyRequest = true)]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(ServiceRequestLimits.MaxUploadRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = ServiceRequestLimits.MaxUploadRequestBytes)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> UploadPhotos(
        Guid id,
        [FromForm] List<IFormFile> photos,
        [FromQuery] WorkPhotoPhase phase = WorkPhotoPhase.After,
        CancellationToken cancellationToken = default)
    {
        var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        if (supplierOrgId is null) return NotFound();

        if (photos is not { Count: > 0 })
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "ServiceRequestPhotosRequired");

        if (!Enum.IsDefined(phase))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "ServiceRequestPhotoPhaseInvalid");

        var updated = await serviceRequestService.AddWorkPhotosAsync(id, supplierOrgId.Value, photos, phase, cancellationToken);
        return Ok(MapDtoForSupplier(updated));
    }

    /// <summary>
    /// The host adds a photo of what has to be done (JPEG, PNG or WebP, field <c>file</c>), at most five, while the request waits for an
    /// answer. Both sides see it; it is optional. 422 <c>service_request_photo_invalid</c>, <c>service_request_photo_limit_reached</c>,
    /// <c>service_request_invalid_transition</c> once the request was answered; 404 <c>service_request_not_found</c> outside the scope.
    /// </summary>
    [HttpPost("{id:guid}/request-photos")]
    [FeatureGate(FeatureFlags.ServiceRequestPhotos)]
    [Authorize(Policy = CasazenPolicies.ServiceRequestWrite)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(ServiceRequestLimits.MaxPhotoRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = ServiceRequestLimits.MaxPhotoRequestBytes)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> AddRequestPhoto(
        Guid id,
        IFormFile? file,
        [FromForm] string? caption,
        CancellationToken cancellationToken)
    {
        if (file is null)
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "ServiceRequestPhotosRequired");

        return await HostActionAsync(
            id,
            ServiceRequestOperations.Write,
            hostOrgId => serviceRequestService.AddRequestPhotoAsync(id, RequestPhotoSide.Host, hostOrgId, file, caption, cancellationToken),
            cancellationToken);
    }

    /// <summary>The supplier adds a photo to go with its quote: same rules and answers as <see cref="AddRequestPhoto"/>.</summary>
    [HttpPost("{id:guid}/quote-photos")]
    [FeatureGate(FeatureFlags.ServiceRequestPhotos)]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(ServiceRequestLimits.MaxPhotoRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = ServiceRequestLimits.MaxPhotoRequestBytes)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> AddQuotePhoto(
        Guid id,
        IFormFile? file,
        [FromForm] string? caption,
        CancellationToken cancellationToken)
    {
        var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        if (supplierOrgId is null) return NotFound();

        if (file is null)
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "ServiceRequestPhotosRequired");

        var updated = await serviceRequestService.AddRequestPhotoAsync(id, RequestPhotoSide.Supplier, supplierOrgId.Value, file, caption, cancellationToken);
        return Ok(MapDtoForSupplier(updated));
    }

    /// <summary>
    /// The supplier ticks (<c>done: true</c>) or unticks an item of the job's to-do list while the job is taken or under way. Not behind
    /// <c>Features:ServiceWorkProof</c>: a list a job already has is followed to the end. 422 <c>service_request_checklist_item_unknown</c>
    /// for an id the job does not have, <c>service_request_invalid_transition</c> outside taken and under way; 409 when the job changed meanwhile.
    /// </summary>
    [HttpPost("{id:guid}/checklist")]
    [SupplierDelegable(AgencyRequest = true)]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> MarkChecklistItem(
        Guid id,
        [FromBody] MarkChecklistItemRequest request,
        CancellationToken cancellationToken)
    {
        var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        if (supplierOrgId is null) return NotFound();

        var updated = await serviceRequestService.MarkChecklistItemAsync(id, supplierOrgId.Value, request.ItemId, request.Done, cancellationToken);
        return Ok(MapDtoForSupplier(updated));
    }

    /// <summary>
    /// A photo of the work (SP-04), for the supplier it was sent to or for the host of the request (<c>property.read</c>,
    /// short-rent). Private file: only here, never cached; 404 <c>service_request_not_found</c> for a request outside the
    /// caller's scope, 404 <c>service_request_photo_not_found</c> for a photo the request does not have.
    /// </summary>
    [HttpGet("{id:guid}/photos/{photoId:guid}")]
    [ProducesResponseType(typeof(FileStreamResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPhoto(Guid id, Guid photoId, CancellationToken cancellationToken)
    {
        ServiceRequest? request = null;
        var isSupplier = await SatisfiesAsync(CasazenPolicies.Supplier);
        if (isSupplier)
        {
            var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
            if (supplierOrgId is not null)
                request = await serviceRequestService.GetByIdForSupplierAsync(id, supplierOrgId.Value, cancellationToken);
        }

        if (request is null)
        {
            if (!await SatisfiesAsync(CasazenPolicies.PropertyRead))
                return isSupplier ? ServiceRequestNotFound() : Forbid();

            if (CommercialAccessFilter.Denied(HttpContext, "operations") is { } denied)
                return denied;

            var scope = await GetHostScopeAsync(cancellationToken);
            if (scope is null) return Unauthorized();

            request = await serviceRequestService.GetByIdForHostAsync(id, scope, ServiceRequestRentalContext.ShortRent, cancellationToken);
        }

        return await ServiceRequestPhotoResults.ForAsync(this, serviceRequestService, request, photoId, cancellationToken);
    }

    /// <summary>
    /// The supplier refuses a new request: the reason is required, at most 500 characters (400 otherwise, A4-18). Same
    /// errors as <see cref="Take"/>.
    /// </summary>
    [HttpPost("{id:guid}/reject")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> Reject(
        Guid id,
        [FromBody] RejectServiceRequestRequest request,
        CancellationToken cancellationToken)
    {
        var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        if (supplierOrgId is null) return NotFound();

        var updated = await serviceRequestService.RejectAsync(
            id, supplierOrgId.Value, request.Reason, cancellationToken);
        return Ok(MapDtoForSupplier(updated));
    }

    /// <summary>
    /// Cancels a request (SP-04), with a reason (required, at most 500 characters, 400 otherwise) shown to the other party, who is
    /// told. Serves both sides and evaluates the policy of the branch it takes: the <b>supplier</b> it was sent to
    /// (<see cref="CasazenPolicies.Supplier"/>) cancels before the work started (<c>Richiesto</c>, <c>PresoInCarico</c>); the
    /// <b>host</b> (<c>property.write</c> on the property, short-rent) cancels up to and including the work in progress. 422
    /// <c>service_request_invalid_transition</c> from any other status (the work is done, rejected, paid, already cancelled); 404
    /// <c>service_request_not_found</c> outside the caller's scope; 409 <c>service_request_state_changed</c> on a concurrent change.
    /// </summary>
    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> Cancel(
        Guid id,
        [FromBody] CancelServiceRequestRequest request,
        CancellationToken cancellationToken)
    {
        var isSupplier = await SatisfiesAsync(CasazenPolicies.Supplier);
        if (isSupplier)
        {
            var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
            if (supplierOrgId is not null
                && await serviceRequestService.GetByIdForSupplierAsync(id, supplierOrgId.Value, cancellationToken) is not null)
            {
                var cancelled = await serviceRequestService.CancelAsSupplierAsync(id, supplierOrgId.Value, request.Reason, cancellationToken);
                return Ok(MapDtoForSupplier(cancelled));
            }
        }

        if (!await SatisfiesAsync(CasazenPolicies.PropertyWrite))
            return isSupplier ? ServiceRequestNotFound() : Forbid();

        if (CommercialAccessFilter.Denied(HttpContext, "operations") is { } denied)
            return denied;

        return await HostActionAsync(
            id, hostOrgId => serviceRequestService.CancelAsHostAsync(id, hostOrgId, request.Reason, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// The supplier proposes another time for a new request (SP-04): the proposal is saved and the host told, and the request
    /// stays <c>Richiesto</c> until the host answers (<c>POST {id}/proposal/accept</c> or <c>reject</c>). A new proposal replaces
    /// the old one. The time is checked with the supplier's agenda (409 <c>supplier_slot_unavailable</c>); 422
    /// <c>service_request_invalid_transition</c> unless the request is new, <c>service_request_time_invalid</c> when the length of
    /// the work is unknown. Same errors as <see cref="Take"/>.
    /// </summary>
    [HttpPost("{id:guid}/propose-time")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> ProposeTime(
        Guid id,
        [FromBody] ProposeServiceRequestTimeRequest request,
        CancellationToken cancellationToken)
    {
        var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        var userId = User.GetUserId();
        if (supplierOrgId is null || userId is null) return NotFound();

        var updated = await serviceRequestService.ProposeTimeAsync(
            id,
            supplierOrgId.Value,
            userId,
            new ProposeServiceRequestTimeCommand(request.StartUtc!.Value, request.EndUtc, request.Message),
            cancellationToken);
        return Ok(MapDtoForSupplier(updated));
    }

    [HttpPost("{id:guid}/proposal/accept")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> AcceptProposal(Guid id, CancellationToken cancellationToken) =>
        HostActionAsync(id, hostOrgId => serviceRequestService.AcceptProposalAsync(id, hostOrgId, cancellationToken), cancellationToken);

    [HttpPost("{id:guid}/proposal/reject")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> RejectProposal(Guid id, CancellationToken cancellationToken) =>
        HostActionAsync(id, hostOrgId => serviceRequestService.RejectProposalAsync(id, hostOrgId, cancellationToken), cancellationToken);

    /// <summary>
    /// The supplier answers a new request with a quote (SP-04b): lines (1 to 20, each a description and an amount in cents), a note, and
    /// optionally another time instead of the one the request has. The request stays <c>Richiesto</c> with the quote waiting for the customer
    /// (<c>quote</c> in the answer, with <c>sentAt</c> to send back when answering it), and the host is told. A new quote replaces the one
    /// that waited and the proposed time (one offer at a time); the quote holds no slot. 400 <c>validation_error</c> for a malformed body, 422
    /// <c>service_request_quote_invalid</c> for lines or a total outside the limits, <c>service_request_invalid_transition</c> unless the
    /// request is new, <c>service_request_time_invalid</c>; 409 <c>supplier_slot_unavailable</c> / <c>supplier_commitment_conflict</c> for
    /// another time the supplier cannot do. Same errors as <see cref="Take"/>.
    /// </summary>
    [HttpPost("{id:guid}/quote")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> SendQuote(
        Guid id,
        [FromBody] SendServiceRequestQuoteRequest request,
        CancellationToken cancellationToken)
    {
        var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        var userId = User.GetUserId();
        if (supplierOrgId is null || userId is null) return NotFound();

        var updated = await serviceRequestService.SendQuoteAsync(
            id,
            supplierOrgId.Value,
            userId,
            new SendServiceRequestQuoteCommand(
                (request.Lines ?? []).Select(line => new ServiceRequestQuoteLine(line.Label, line.AmountCents)).ToList(),
                request.Note,
                request.ScheduledStartUtc,
                request.ScheduledEndUtc),
            cancellationToken);
        return Ok(MapDtoForSupplier(updated));
    }

    [HttpPost("{id:guid}/quote/withdraw")]
    [Authorize(Policy = CasazenPolicies.Supplier)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> WithdrawQuote(Guid id, CancellationToken cancellationToken)
    {
        var supplierOrgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        if (supplierOrgId is null) return NotFound();

        var updated = await serviceRequestService.WithdrawQuoteAsync(id, supplierOrgId.Value, cancellationToken);
        return Ok(MapDtoForSupplier(updated));
    }

    [HttpPost("{id:guid}/quote/accept")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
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
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> RejectQuote(
        Guid id,
        [FromBody] AnswerServiceRequestQuoteRequest request,
        CancellationToken cancellationToken) =>
        HostActionAsync(
            id, hostOrgId => serviceRequestService.RejectQuoteAsync(id, hostOrgId, request.QuoteSentAt!.Value, cancellationToken), cancellationToken);

    [HttpPost("{id:guid}/remind")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> Remind(Guid id, CancellationToken cancellationToken) =>
        HostActionAsync(id, hostOrgId => serviceRequestService.RemindAsync(id, hostOrgId, cancellationToken), cancellationToken);

    /// <summary>
    /// Who pays the intervention (<c>Features:InterventionPayer</c>, 404 while off): <c>{ "payer": "Agency" | "Owner" }</c> (any other value is 400 <c>validation_error</c>), while the
    /// request is new, taken or in progress. <c>servicerequest.write</c> on the request's property. 422 <c>service_request_payer_locked</c> once the
    /// work is completed, <c>service_request_payer_owner_missing</c> when the property has no owner today; 404 <c>service_request_not_found</c> outside the caller's scope; 409 <c>service_request_state_changed</c>.
    /// </summary>
    [HttpPatch("{id:guid}/payer")]
    [FeatureGate(FeatureFlags.InterventionPayer)]
    [Authorize(Policy = CasazenPolicies.ServiceRequestWrite)]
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
        HostActionAsync(
            id,
            ServiceRequestOperations.Write,
            hostOrgId => interventions.SetPayerAsync(id, hostOrgId, request.Payer!.Value, cancellationToken),
            cancellationToken);

    /// <summary>
    /// Sends a request nobody answered yet to another supplier of the org (<c>Features:InterventionPayer</c>, 404 while off):
    /// <c>{ "supplierOrgId": "…" }</c>, a supplier the host could send a new request to for the same property. The new supplier is told as for a
    /// new request; the previous one no longer sees it. The service and the estimate of the previous supplier are dropped, a quote or a proposed
    /// time it sent is withdrawn. <c>servicerequest.write</c> on the request's property. 404 <c>supplier_not_found</c>; 422
    /// <c>service_request_reassign_not_allowed</c> (taken, closed or with backups), <c>service_request_reassign_same_supplier</c>,
    /// <c>service_request_supplier_inactive</c>, <c>service_request_supplier_outside_comune</c>, <c>service_request_supplier_currency_mismatch</c>;
    /// 409 <c>supplier_commitment_conflict</c>, <c>service_request_state_changed</c>.
    /// </summary>
    [HttpPost("{id:guid}/reassign")]
    [FeatureGate(FeatureFlags.InterventionPayer)]
    [Authorize(Policy = CasazenPolicies.ServiceRequestWrite)]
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

        return HostActionAsync(
            id,
            ServiceRequestOperations.Write,
            hostOrgId => interventions.ReassignAsync(id, hostOrgId, request.SupplierOrgId, userId, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// The stars the host gives the supplier for a job that was done (<c>Features:SupplierRatings</c>, 404 while off): <c>{ "rating": 1-5 }</c>, one
    /// vote per request that a new one replaces. <c>servicerequest.write</c> on the request's property. 422
    /// <c>service_request_rating_not_allowed</c> while the work is not completed; 404 <c>service_request_not_found</c> outside the caller's scope.
    /// </summary>
    [HttpPut("{id:guid}/rating")]
    [FeatureGate(FeatureFlags.SupplierRatings)]
    [Authorize(Policy = CasazenPolicies.ServiceRequestWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> RateSupplier(
        Guid id,
        [FromBody] RateServiceRequestSupplierRequest request,
        [FromServices] IServiceRequestInterventionActions interventions,
        CancellationToken cancellationToken) =>
        HostActionAsync(
            id,
            ServiceRequestOperations.Write,
            hostOrgId => interventions.RateSupplierAsync(id, hostOrgId, request.Rating!.Value, cancellationToken),
            cancellationToken);

    private Task<ActionResult<ServiceRequestDto>> HostActionAsync(
        Guid id,
        Func<Guid, Task<ServiceRequest>> action,
        CancellationToken cancellationToken) =>
        HostActionAsync(id, PropertyOperations.Write, action, cancellationToken);

    private async Task<ActionResult<ServiceRequestDto>> HostActionAsync(
        Guid id,
        HostOperationRequirement operation,
        Func<Guid, Task<ServiceRequest>> action,
        CancellationToken cancellationToken)
    {
        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        var existing = await serviceRequestService.GetByIdForHostAsync(
            id, scope, ServiceRequestRentalContext.ShortRent, cancellationToken);
        if (existing is null) return ServiceRequestNotFound();

        if (HostServiceRequestAccess.ResourceOf(existing, scope) is not { } resource ||
            !await authorizationService.IsAuthorizedAsync(User, resource, operation))
            return Forbid();

        return Ok(await HostDtoAsync(await action(scope.OrgId), scope.OrgId, cancellationToken));
    }

    [HttpPost("{id:guid}/final-amount/confirm")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public Task<ActionResult<ServiceRequestDto>> ConfirmFinalAmount(Guid id, CancellationToken cancellationToken) =>
        HostActionAsync(id, hostOrgId => serviceRequestService.ConfirmFinalAmountAsync(id, hostOrgId, cancellationToken), cancellationToken);

    /// <summary>
    /// The PaymentIntent the signed-in host confirms with the Stripe Payment Element to pay a request paid inside CasaZen, without
    /// the emailed link (SP-15a): <c>property.write</c> on the request's property, the same session as
    /// <c>POST api/public/service-payments/{id}/payment-session</c>. 404 <c>service_request_not_found</c> outside the caller's
    /// scope, <c>service_payment_not_found</c> when the request has no payment; 409 <c>service_payment_not_payable</c> /
    /// <c>service_payment_in_flight</c>.
    /// </summary>
    [HttpPost("{id:guid}/payment-session")]
    [Authorize(Policy = CasazenPolicies.PropertyWrite)]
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
            id, scope, ServiceRequestRentalContext.ShortRent, cancellationToken);
        if (existing is null) return ServiceRequestNotFound();

        if (HostServiceRequestAccess.ResourceOf(existing, scope) is not { } resource ||
            !await authorizationService.IsAuthorizedAsync(User, resource, PropertyOperations.Write))
            return Forbid();

        Response.Headers.CacheControl = "private, no-store";
        return Ok(ServicePaymentSessionDto.From(await supplierPayments.CreateHostSessionAsync(id, scope.OrgId, cancellationToken)));
    }

    /// <summary>
    /// Host marks a completed short-rent request as paid (manual flag, no Stripe transfer): <c>servicerequest.write</c> on the
    /// request's property. A request outside the caller's host scope, or a long-rent one, is 404
    /// <c>service_request_not_found</c>; a request that is not completed is 422
    /// <c>service_request_invalid_transition</c>; a request paid inside CasaZen (<c>paymentMode: Online</c>, SP-15a) is 422
    /// <c>service_request_online_payment</c> (it is paid with the link; decision D5); 409 <c>service_request_state_changed</c> on
    /// a concurrent change.
    /// </summary>
    [HttpPost("{id:guid}/mark-paid")]
    [Authorize(Policy = CasazenPolicies.ServiceRequestWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> MarkPaid(Guid id, CancellationToken cancellationToken)
    {
        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        var existing = await serviceRequestService.GetByIdForHostAsync(
            id, scope, ServiceRequestRentalContext.ShortRent, cancellationToken);
        if (existing is null) return ServiceRequestNotFound();

        if (HostServiceRequestAccess.ResourceOf(existing, scope) is not { } resource ||
            !await authorizationService.IsAuthorizedAsync(User, resource, ServiceRequestOperations.Write))
            return Forbid();

        var updated = await serviceRequestService.MarkPaidAsync(id, scope.OrgId, cancellationToken);
        return Ok(await HostDtoAsync(updated, scope.OrgId, cancellationToken));
    }

    /// <summary>
    /// "Tutto a posto" (SP-15c-b, decision VT-D1): the host says the work of a completed short-rent request paid inside CasaZen is fine, and the
    /// money CasaZen holds for it goes to the supplier at once, without waiting for the time after the charge. Same permission as
    /// <see cref="MarkPaid"/> (<c>servicerequest.write</c> on the request's property). 404 <c>service_request_not_found</c> outside the caller's
    /// scope or for a long-rent request; 422 <c>service_payment_not_confirmable</c> when there is nothing to release (the request is not paid
    /// inside CasaZen, the payer has not paid yet, it is closed or a dispute stopped it); asking again once the supplier was paid answers the
    /// request and does nothing. If the transfer cannot be made right now the host's word stands and the job makes it.
    /// </summary>
    [HttpPost("{id:guid}/confirm-ok")]
    [Authorize(Policy = CasazenPolicies.ServiceRequestWrite)]
    [ProducesResponseType(typeof(ServiceRequestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceRequestDto>> ConfirmOk(Guid id, CancellationToken cancellationToken)
    {
        var scope = await GetHostScopeAsync(cancellationToken);
        if (scope is null) return Unauthorized();

        var existing = await serviceRequestService.GetByIdForHostAsync(
            id, scope, ServiceRequestRentalContext.ShortRent, cancellationToken);
        if (existing is null) return ServiceRequestNotFound();

        if (HostServiceRequestAccess.ResourceOf(existing, scope) is not { } resource ||
            !await authorizationService.IsAuthorizedAsync(User, resource, ServiceRequestOperations.Write))
            return Forbid();

        var updated = await serviceRequestService.ConfirmOkAsHostAsync(id, scope.OrgId, cancellationToken);
        return Ok(await HostDtoAsync(updated, scope.OrgId, cancellationToken));
    }

    internal static ObjectResult ServiceRequestNotFound(ControllerBase controller) =>
        controller.ApiProblem(
            StatusCodes.Status404NotFound, ServiceRequestErrorCodes.NotFound, ServiceRequestErrorCodes.NotFoundMessageKey);

    private ObjectResult ServiceRequestNotFound() => ServiceRequestNotFound(this);

    private async Task<bool> SatisfiesAsync(string policy) =>
        (await authorizationService.AuthorizeAsync(User, policy)).Succeeded;

    private async Task<HostScope?> GetHostScopeAsync(CancellationToken cancellationToken)
    {
        var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
        return orgId is null ? null : await hostScopeResolver.ResolveHostScopeAsync(User, orgId.Value, cancellationToken);
    }

    private async Task<ActionResult?> AuthorizeListFiltersAsync(
        Guid? propertyId,
        Guid? bookingId,
        CancellationToken cancellationToken)
    {
        if (bookingId is { } stayId)
        {
            var booking = await hostResources.ForBookingAsync(stayId, cancellationToken);
            if (booking is null)
                return this.ApiProblem(StatusCodes.Status404NotFound, "booking_not_found", "BookingNotFound");

            if (!await authorizationService.IsAuthorizedAsync(User, booking, PropertyOperations.Read))
                return Forbid();
        }

        return propertyId is { } id
            ? await AuthorizePropertyAsync(id, PropertyOperations.Read, cancellationToken)
            : null;
    }

    private Task<ActionResult?> AuthorizeTargetAsync(
        Guid? propertyId,
        Guid orgId,
        HostOperationRequirement operation,
        CancellationToken cancellationToken) =>
        propertyId is { } id
            ? AuthorizePropertyAsync(id, operation, cancellationToken)
            : HostServiceRequestAccess.AuthorizeWithoutPropertyAsync(
                this, features, hostScopeResolver, authorizationService, orgId, operation, cancellationToken);

    private async Task<ActionResult?> AuthorizePropertyAsync(
        Guid propertyId,
        HostOperationRequirement operation,
        CancellationToken cancellationToken)
    {
        var property = await hostResources.ForPropertyAsync(propertyId, cancellationToken);
        if (property is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, "property_not_found", "PropertyNotFound");

        return await authorizationService.IsAuthorizedAsync(User, property, operation) ? null : Forbid();
    }

    internal static ServiceRequestDto MapDto(ServiceRequest r) => Map(r, forSupplier: false);

    internal static async Task<List<ServiceRequestDto>> MapForHostAsync(
        IServiceRequestService service,
        Guid hostOrgId,
        IReadOnlyList<ServiceRequest> requests,
        CancellationToken cancellationToken)
    {
        var items = requests.Select(r => (Request: r, Dto: MapDto(r))).ToList();
        await AttachGroupsAsync(service, hostOrgId, items, cancellationToken);
        return [.. items.Select(item => item.Dto)];
    }

    internal static async Task AttachGroupsAsync(
        IServiceRequestService service,
        Guid hostOrgId,
        IReadOnlyList<(ServiceRequest Request, ServiceRequestDto Dto)> items,
        CancellationToken cancellationToken)
    {
        var groupIds = items.Where(item => item.Request.GroupId is not null).Select(item => item.Request.GroupId!.Value).Distinct().ToList();
        if (groupIds.Count == 0)
            return;

        var groups = (await service.GetGroupViewsAsync(hostOrgId, groupIds, cancellationToken)).ToDictionary();
        foreach (var (request, dto) in items)
        {
            if (request.GroupId is { } groupId && groups.TryGetValue(groupId, out var group))
                dto.Group = ServiceRequestDtoParts.ToGroupDto(group);
        }
    }

    /// <summary>
    /// The request as the host of the short-rent context reads it (SR-08a): <see cref="MapDto(ServiceRequest)"/> and, from
    /// <paramref name="extras"/>, the city of the property, the stay, the contact of the supplier and what the host can do. The supplier
    /// never gets these: <see cref="MapDtoForSupplier"/> leaves them out.
    /// </summary>
    internal static ServiceRequestDto MapDto(ServiceRequest r, HostServiceRequestExtras? extras)
    {
        var dto = Map(r, forSupplier: false);
        if (extras is null)
            return dto;

        dto.PaymentStatus = extras.PaymentStatus;
        dto.PaymentAmountCents = extras.PaymentAmountCents;
        dto.PaymentRefundedCents = extras.PaymentRefundedCents;
        dto.PaymentGuaranteeCents = extras.PaymentGuaranteeCents;
        dto.ReleaseAtUtc = extras.ReleaseAtUtc;
        dto.ServiceInvoiceNumber = extras.ServiceInvoiceNumber;
        dto.PropertyCity = extras.PropertyCity;
        dto.PropertyCode = extras.PropertyCode;
        dto.PropertyAddress = extras.PropertyAddress;
        dto.CreatedByCleaningRoutine = extras.CreatedByCleaningRoutine;
        dto.AgentRunId = extras.AgentRunId;
        dto.Stay = extras.Stay is null
            ? null
            : new ServiceRequestStayDto
            {
                BookingId = extras.Stay.BookingId,
                GuestName = extras.Stay.GuestName,
                CheckIn = extras.Stay.CheckIn,
                CheckOut = extras.Stay.CheckOut,
                ArrivalTime = extras.Stay.ArrivalTime,
            };
        dto.SupplierContact = extras.SupplierContact is null
            ? null
            : new ServiceRequestSupplierContactDto { Phone = extras.SupplierContact.Phone, Email = extras.SupplierContact.Email, HostOrigin = extras.SupplierContact.HostOrigin };
        dto.HostAction = new ServiceRequestHostActionDto { Kind = extras.Action.Kind, RemindAvailableAt = extras.Action.RemindAvailableAt };
        dto.AvailableActions = extras.Action.Available;
        return dto;
    }

    private async Task<ServiceRequestDto> HostDtoAsync(ServiceRequest request, Guid hostOrgId, CancellationToken cancellationToken)
    {
        var extras = await hostReader.DescribeAsync(hostOrgId, [request], cancellationToken);
        var dto = MapDto(request, extras.GetValueOrDefault(request.Id));
        await AttachGroupsAsync(serviceRequestService, hostOrgId, [(request, dto)], cancellationToken);
        return dto;
    }

    internal static ServiceRequestDto MapDtoForSupplier(ServiceRequest r) => Map(r, forSupplier: true);

    private static ServiceRequestDto Map(ServiceRequest r, bool forSupplier)
    {
        var disclosed = !forSupplier || SupplierJobDisclosure.IsDisclosed(r.Status);
        var photosPath = forSupplier || r.RentalContext == ServiceRequestRentalContext.ShortRent
            ? ServiceRequestDtoParts.ShortRentBasePath
            : ServiceRequestDtoParts.LongRentBasePath;
        var checklist = ServiceRequestJson.ReadChecklist(r.ChecklistJson);

        return new ServiceRequestDto
        {
            Id = r.Id,
            OrgId = r.OrgId,
            BookingId = r.BookingId,
            RentalContext = r.RentalContext.ToString(),
            Kind = r.Kind.ToString(),
            PropertyId = r.PropertyId,
            PropertyName = disclosed ? r.Property?.Name : null,
            Location = r.PropertyId is null ? r.Location : null,
            LeaseId = forSupplier ? null : r.LeaseContractId,
            SupplierOrgId = r.SupplierOrgId,
            SupplierName = r.SupplierOrg?.DisplayName ?? r.SupplierOrg?.Name,
            Category = r.Category,
            Urgency = r.Urgency.ToString(),
            Notes = disclosed && !string.IsNullOrWhiteSpace(r.Notes) ? r.Notes : null,
            Status = r.Status.ToString(),
            TakenAt = r.TakenAt,
            TakenByUserId = r.TakenByUserId,
            CompletedAt = r.CompletedAt,
            PaidAt = r.PaidAt,
            ChargeToGuest = r.ChargeToGuest,
            Payer = forSupplier ? null : r.Payer.ToString(),
            ReassignedAt = forSupplier ? null : r.ReassignedAt,
            HostRating = forSupplier ? null : r.HostRating,
            RejectionReason = r.RejectionReason,
            CreatedAt = r.CreatedAt,
            UpdatedAt = r.UpdatedAt,
            History = ServiceRequestHistory
                .Build(
                    new ServiceRequestMilestones(
                        r.Status,
                        r.CreatedAt,
                        r.UpdatedAt,
                        r.TakenAt,
                        r.CompletedAt,
                        r.PaidAt,
                        r.RejectionReason,
                        r.StartedAt,
                        r.CancelledAt,
                        r.CancellationReason,
                        r.CancelledBy,
                        PaidBy: r.PaidBy,
                        Requester: r.RentalContext == ServiceRequestRentalContext.Showcase ? ServiceRequestActorParty.Customer : ServiceRequestActorParty.Host,
                        AutoAccepted: r.AutoAccepted),
                    takenByName: null)
                .Select(h => ServiceRequestHistoryEntryDto.From(h))
                .ToList(),
            Source = SupplierRequestSources.Of(r.Source),
            ServiceListingId = r.ServiceListingId,
            ServiceName = r.ServiceNameSnapshot,
            ScheduledStart = r.ScheduledStartUtc,
            ScheduledEnd = r.ScheduledEndUtc,
            RespondBy = r.Status == ServiceRequestStatus.Richiesto ? r.ResponseDueAt : null,
            StartedAt = r.StartedAt,
            Price = ServiceRequestDtoParts.ToPriceDto(
                r.EstimatedAmountCents,
                r.QuotedAmountCents,
                r.FinalAmountCents,
                r.FinalAmountNeedsConfirmation,
                ServiceRequestJson.ReadPriceLines(r.PriceLinesJson),
                r.Currency),
            CancelledAt = r.CancelledAt,
            CancelledBy = r.CancelledBy?.ToString(),
            CancellationReason = r.CancellationReason,
            CompletionNotes = r.CompletionNotes,
            Photos = ServiceRequestDtoParts.ToRequestPhotoDtos(r.Id, RequestPhotos.Read(r.RequestPhotosJson), photosPath),
            CanAddPhotos = r.RentalContext != ServiceRequestRentalContext.LongRent
                           && RequestPhotos.CanAdd(r.Status, r.RequestPhotosJson, forSupplier ? RequestPhotoSide.Supplier : RequestPhotoSide.Host),
            WorkPhotos = ServiceRequestDtoParts.ToPhotoDtos(r.Id, ServiceRequestJson.ReadPhotos(r.WorkPhotosJson), photosPath),
            Checklist = ServiceRequestDtoParts.ToChecklistDtos(checklist),
            RequiredAfterPhotos = ServiceRequestCompletion.RequiredAfterPhotos(r.Category, checklist.Count > 0),
            RequiredBeforePhotos = ServiceRequestCompletion.RequiredBeforePhotos(r.Category, checklist.Count > 0),
            ProofKind = ServiceRequestCompletion.ProofKind(r.Category, checklist.Count > 0),
            Proposal = ServiceRequestDtoParts.ToProposalDto(r.ProposedStartUtc, r.ProposedEndUtc, r.ProposedAt, r.ProposalMessage),
            Quote = ServiceRequestDtoParts.ToQuoteDto(ServiceRequestQuoteRules.PendingOf(r)),
            LastRemindedAt = r.LastRemindedAt,
            RequiresPrepayment = r.HostSurchargePercent > 0,
            PaymentMode = r.PaymentMode.ToString(),
            AutoAccepted = r.AutoAccepted,
        };
    }

    private static SupplierMatchResponse MapMatchResult(SupplierMatchResult result) => new()
    {
        Recommended = result.Recommended is null ? null : MapCandidate(result.Recommended),
        Alternatives = result.Alternatives.Select(MapCandidate),
        ExternalSuggestions = result.ExternalSuggestions.Select(e => new ExternalSupplierSuggestionDto
        {
            Name = e.Name,
            Address = e.Address,
            Phone = e.Phone,
            Email = e.Email,
            Rating = e.Rating,
            ReviewCount = e.ReviewCount,
            GoogleMapsUrl = e.GoogleMapsUrl,
            WebsiteUrl = e.WebsiteUrl,
            Source = e.Source,
        }),
        UsedExternalFallback = result.UsedExternalFallback,
    };

    private static SupplierMatchCandidateDto MapCandidate(SupplierMatchCandidate c) => new()
    {
        OrgId = c.OrgId,
        LegalName = c.LegalName,
        Phone = c.Phone,
        Email = c.Email,
        Bio = c.Bio,
        MatchScore = c.MatchScore,
        MatchReason = c.MatchReason,
        Source = c.Source,
        ReasonGeneratedByAi = c.ReasonGeneratedByAi,
    };
}
