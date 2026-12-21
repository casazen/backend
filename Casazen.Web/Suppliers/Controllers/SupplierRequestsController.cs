using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Suppliers.Contracts;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.ServiceRequests;
using Casazen.Web.DTOs.Supplier;
using Casazen.Web.Infrastructure;
using Casazen.Web.Suppliers.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// The supplier console's work on its requests (SP-04): take several new requests at once, the home of the console ("Oggi"), and
/// its activation checklist; and (SP-15a) the payment of a completed request: ask for it or remind the payer
/// (<c>requests/{id}/payment-request</c>, behind the flag <c>SupplierOnlinePayments</c>) and record a payment received outside
/// CasaZen (<c>requests/{id}/payment/offline</c>, not behind it). Every route is scoped to the caller's own supplier org (its supplier link, never a value of the
/// request). Not behind a feature flag. The inbox (<c>GET api/supplier/inbox</c>) and the single transitions
/// (<c>api/service-requests/{id}/take|start|complete|reject|cancel|propose-time</c>) are in <see cref="SupplierProfileController"/>
/// and <see cref="ServiceRequestsController"/>. Context <c>docs/documentazione-tecnica.md#12-marketplace-fornitori-e-interventi</c>.
/// </summary>
/// <remarks>
/// Errors: 404 <c>not_found</c> when the caller has no supplier org; 400 <c>validation_error</c> for a batch with no id or with
/// more than 20.
/// </remarks>
[ApiController]
[Route("api/supplier")]
[Authorize(Policy = CasazenPolicies.Supplier)]
public class SupplierRequestsController(
    IServiceRequestService serviceRequests,
    ISupplierTodayService today,
    ISupplierOrgContextResolver supplierOrgContextResolver) : ControllerBase
{
    /// <summary>
    /// Takes several new requests at once. An agency admin working for the supplier (<c>X-Casazen-Delegated-Supplier</c>) takes only
    /// the agency's own requests: any other is answered <c>supplier_delegation_not_agency_request</c> and left to the supplier.
    /// </summary>
    [HttpPost("inbox/accept")]
    [SupplierDelegable]
    [ProducesResponseType(typeof(AcceptServiceRequestsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AcceptServiceRequestsResponse>> AcceptMany(
        [FromBody] AcceptServiceRequestsRequest request,
        [FromServices] ISupplierDelegationContext delegation,
        [FromServices] ISupplierDelegationService delegationService,
        CancellationToken cancellationToken)
    {
        var orgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        var userId = User.GetUserId();
        if (orgId is null || userId is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "SupplierProfileNotFound");

        var ids = request.Ids!;
        IReadOnlyList<ServiceRequestBatchResult> results;
        if (delegation.Grant is { } grant)
        {
            var agencyIds = await delegationService.AgencyRequestIdsAsync(grant, ids, cancellationToken);
            var allowed = ids.Where(agencyIds.Contains).ToList();
            var accepted = allowed.Count == 0
                ? []
                : await serviceRequests.AcceptManyAsync(orgId.Value, userId, allowed, cancellationToken);
            results = SupplierDelegation.MergeAgencyOnly(ids, agencyIds, accepted);
        }
        else
        {
            results = await serviceRequests.AcceptManyAsync(orgId.Value, userId, ids, cancellationToken);
        }

        return Ok(new AcceptServiceRequestsResponse
        {
            Results = results.Select(result => new AcceptServiceRequestResultDto
            {
                Id = result.Id,
                Accepted = result.Accepted,
                Status = result.Status?.ToString(),
                Code = result.Code,
                Message = result.MessageKey is null
                    ? null
                    : ApiProblemDetails.Create(
                        HttpContext, StatusCodes.Status422UnprocessableEntity, result.Code, result.MessageKey, result.MessageArgs).Detail,
            }).ToList(),
            Accepted = results.Count(result => result.Accepted),
            Failed = results.Count(result => !result.Accepted),
        });
    }

    /// <summary>
    /// The home of the console (SP-04): the jobs of today (taken, in progress, completed or paid, the first in time first), the new
    /// requests to answer with the most urgent first (and how many there are), the earnings of the month from the <b>final amounts
    /// of the jobs completed</b> (<c>earnings.estimated</c> is true until the payments of SP-15 exist), what is left to collect,
    /// and the average time to answer (<c>takenAt − createdAt</c> over the last 90 days). The items follow the inbox's privacy
    /// rule (decision D9). With <c>days</c> (SP-04e, from 1 to 7, 1 by default) the jobs go from today to today plus
    /// <c>days</c> minus one (at most 50): "today and the next days" in one call; the rest is unchanged. Every item carries its
    /// <c>phase</c> and, for a completed job, its <c>payment</c> summary. 400 <c>validation_error</c> for <c>days</c> out of range.
    /// </summary>
    [HttpGet("today")]
    [ProducesResponseType(typeof(SupplierTodayDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierTodayDto>> GetToday(
        [FromQuery] int days = 1,
        [FromServices] IServiceDisputeService? disputes = null,
        CancellationToken cancellationToken = default)
    {
        if (days is < 1 or > SupplierTodayLimits.MaxDays)
            return this.ApiProblem(
                StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "SupplierTodayDaysInvalid", SupplierTodayLimits.MaxDays);

        var orgId = await supplierOrgContextResolver.GetOrProvisionSupplierOrgIdAsync(cancellationToken);
        if (orgId is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "SupplierProfileNotFound");

        var dto = SupplierServiceRequestMapper.ToTodayDto(await today.GetTodayAsync(orgId.Value, days, cancellationToken));
        if (disputes is not null)
            await ServiceDisputeBadgeDto.AttachAsync(
                [.. dto.Jobs, .. dto.NewRequests], ids => disputes.FindBadgesForSupplierAsync(ids, orgId.Value, cancellationToken));

        return Ok(dto);
    }

    /// <summary>
    /// The activation checklist (SP-04), each step from what the supplier really did: profile complete, published services, working
    /// hours saved (<c>hoursConfiguredAt</c>), showcase online, first request answered. Since SP-16a it also carries
    /// <c>verification</c> (<c>verified</c> and <c>missing</c>: the "Verificato" badge of decision D11, told whatever the flag
    /// <c>SupplierOnlinePayments</c> says) and <c>paymentsActive</c> (<c>true</c> or <c>false</c> while that flag is on, <c>null</c> with
    /// it off: "not available" is not a "no").
    /// </summary>
    [HttpGet("checklist")]
    [ProducesResponseType(typeof(SupplierChecklistDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierChecklistDto>> GetChecklist(CancellationToken cancellationToken)
    {
        var orgId = await supplierOrgContextResolver.GetOrProvisionSupplierOrgIdAsync(cancellationToken);
        var checklist = orgId is null ? null : await today.GetChecklistAsync(orgId.Value, cancellationToken);
        if (checklist is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "SupplierProfileNotFound");

        return Ok(SupplierServiceRequestMapper.ToChecklistDto(checklist));
    }

    /// <summary>
    /// The supplier asks for the payment of a completed request that is paid inside CasaZen (SP-15a, decision D2), or reminds the
    /// payer: the payment is created when it does not exist yet, a new personal link is emailed to the host (it replaces the
    /// previous one) and at most one request or reminder is sent a day. <b>Behind the flag <c>SupplierOnlinePayments</c></b> (404
    /// before authentication while it is off). 422 <c>supplier_payments_not_ready</c> (the supplier's Stripe account cannot take
    /// charges and payouts), <c>service_payment_not_online</c> (a manual request), <c>service_payment_not_requestable</c> (not
    /// completed), <c>service_payment_amount_unconfirmed</c> (the host has to confirm the amount first),
    /// <c>service_payment_amount_required</c>, <c>service_payment_request_too_soon</c>, <c>service_payment_no_recipient</c>,
    /// <c>service_payment_request_not_sent</c>; 409 when the payment is paid or being processed; 403 for a request that is not the
    /// supplier's (as for the other supplier actions).
    /// </summary>
    [HttpPost("requests/{id:guid}/payment-request")]
    [FeatureGate(FeatureFlags.SupplierOnlinePayments)]
    [ProducesResponseType(typeof(ServicePaymentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServicePaymentDto>> RequestPayment(Guid id, CancellationToken cancellationToken)
    {
        var orgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        if (orgId is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "SupplierProfileNotFound");

        var payment = await serviceRequests.RequestPaymentAsync(id, orgId.Value, cancellationToken);

        return Ok(ServicePaymentDto.From(payment, ServiceRequestStatus.Completato));
    }

    /// <summary>
    /// The supplier records that it was paid outside CasaZen (SP-15a, decision D5): the request becomes <c>Pagato</c>, a payment that
    /// was still waiting is withdrawn (its PaymentIntent canceled), and an offline payment <b>without commission</b> is kept; the
    /// host is told. For a request paid inside CasaZen the <c>reason</c> is required (422
    /// <c>service_payment_offline_reason_required</c>): it is the trace of the exception. A payment already paid or being processed
    /// on Stripe makes it a 409. <b>Not behind the flag</b>: it is what a supplier needs when online payments are not available.
    /// </summary>
    [HttpPost("requests/{id:guid}/payment/offline")]
    [ProducesResponseType(typeof(ServicePaymentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServicePaymentDto>> RecordOfflinePayment(
        Guid id,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] RecordOfflinePaymentRequest? request,
        CancellationToken cancellationToken)
    {
        var orgId = await supplierOrgContextResolver.GetLinkedSupplierOrgIdAsync(cancellationToken);
        var userId = User.GetUserId();
        if (orgId is null || userId is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "SupplierProfileNotFound");

        var payment = await serviceRequests.RecordOfflinePaymentAsync(id, orgId.Value, userId, request?.Reason, cancellationToken);
        return Ok(ServicePaymentDto.From(payment, ServiceRequestStatus.Pagato));
    }
}
