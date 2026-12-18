using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.SupplierPayments.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Validation;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs;
using Casazen.Web.DTOs.Admin;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// The platform admin's tools for the complaints about the jobs paid through CasaZen (SP-15c-c, decision VT-D16): the work queue, one dispute with the
/// words of both parties, and the decision — for the supplier (it is paid) or for the customer (the payer gets back what the admin decides, at most the
/// price minus the commission; CasaZen keeps its commission; the supplier is penalized). <c>AdminOnly</c>.
/// </summary>
/// <remarks>
/// The decision is audited (<c>SupplierAdminAuditAction.ServiceDisputeResolved</c>) and moves money only through the refund machinery of the payments
/// service, under the payment lock. Answers carry ids, names of the supplier, amounts and the words of the two parties (the detail only); never an e-mail,
/// a phone or an address. Context <c>docs/documentazione-tecnica.md#12-marketplace-fornitori-e-interventi</c>.
/// </remarks>
[ApiController]
[Route("api/admin/service-payment-disputes")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
public sealed class AdminServiceDisputesController(
    IServiceDisputeService disputes,
    IServiceDisputeEvidenceService evidence,
    IServiceDisputeAiSettingsService aiSettings,
    Microsoft.Extensions.Options.IOptions<SupplierPaymentsOptions> paymentOptions) : ControllerBase
{
    /// <summary>
    /// The disputes, paginated in SQL: with <c>openOnly</c> the work queue (the ones not decided yet), oldest first; otherwise the newest first.
    /// <c>status</c> is one of the dispute states (anything else leaves the filter off), <c>supplierOrgId</c> one supplier.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(PagedResultDto<AdminServiceDisputeDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<PagedResultDto<AdminServiceDisputeDto>>> List(
        [FromQuery] string? status,
        [FromQuery] Guid? supplierOrgId,
        [FromQuery] bool openOnly = false,
        [FromQuery] string? view = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, ServicePaymentLimits.AdminMaxPageSize);

        ServiceDisputeStatus? statusFilter = EnumNames.TryParseDefined<ServiceDisputeStatus>(status, out var parsed) ? parsed : null;

        var (items, total) = await disputes.ListDisputesAsync(
            new AdminServiceDisputeQuery(statusFilter, supplierOrgId, openOnly, page, pageSize, ParseView(view)), cancellationToken);

        SetNoStore();
        return Ok(new PagedResultDto<AdminServiceDisputeDto>
        {
            Items = items.Select(AdminServiceDisputeDto.From).ToList(),
            TotalCount = total,
            Page = page,
            PageSize = pageSize,
        });
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(AdminServiceDisputeDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AdminServiceDisputeDetailDto>> Get(Guid id, CancellationToken cancellationToken)
    {
        SetNoStore();
        return Ok(AdminServiceDisputeDetailDto.From(await disputes.GetDisputeAsync(id, cancellationToken)));
    }

    /// <summary>
    /// Decides a dispute that reached the admins. <c>for_supplier</c>: the payment goes back to held, due now, and the supplier is paid at the next run of
    /// the funds job. <c>for_customer</c>: the refund of <c>refundCents</c> (or of all the supplier's part that is left) is reserved in the same transaction
    /// and asked of Stripe after it; the payment stays disputed until the refund has succeeded, CasaZen keeps its commission and the supplier is penalized.
    /// The same decision twice answers the same and moves nothing. 404 <c>service_dispute_not_found</c>; 409 <c>service_dispute_awaiting_supplier</c>
    /// (the supplier still has time; <c>supplierReplyDueAt</c>), <c>service_dispute_state_changed</c> (another decision, or the payer withdrew),
    /// <c>service_dispute_payment_changed</c>; 422 <c>service_dispute_outcome_invalid</c>, <c>service_dispute_refund_invalid</c>,
    /// <c>service_dispute_refund_exceeds</c> (<c>maxRefundCents</c>), <c>service_dispute_invalid</c>.
    /// </summary>
    [HttpPost("{id:guid}/resolve")]
    [ProducesResponseType(typeof(AdminServiceDisputeDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<AdminServiceDisputeDetailDto>> Resolve(
        Guid id,
        [FromBody] ResolveServiceDisputeBody body,
        CancellationToken cancellationToken)
    {
        var detail = await disputes.ResolveDisputeAsync(id, body.ToRequest(), ActorUserId(), cancellationToken);
        SetNoStore();
        return Ok(AdminServiceDisputeDetailDto.From(detail));
    }

    [HttpGet("counts")]
    [ProducesResponseType(typeof(AdminServiceDisputeCountsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<AdminServiceDisputeCountsDto>> Counts(CancellationToken cancellationToken)
    {
        var counts = await disputes.CountDisputesAsync(cancellationToken);
        SetNoStore();
        return Ok(new AdminServiceDisputeCountsDto { ToDecide = counts.ToDecide, Ai = counts.Ai, All = counts.All, AwaitingSupplier = counts.AwaitingSupplier });
    }

    [HttpGet("{id:guid}/photos/{photoId:guid}")]
    [ProducesResponseType(typeof(FileStreamResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPhoto(Guid id, Guid photoId, CancellationToken cancellationToken)
    {
        var photo = await evidence.OpenPhotoForAdminAsync(id, photoId, cancellationToken) ?? throw ServiceDisputeErrors.DisputePhotoNotFound();
        SetNoStore();
        return File(photo.Content, photo.ContentType, photo.FileName);
    }

    [HttpGet("{id:guid}/work-photos/{photoId:guid}")]
    [ProducesResponseType(typeof(FileStreamResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetWorkPhoto(Guid id, Guid photoId, CancellationToken cancellationToken)
    {
        var photo = await evidence.OpenWorkPhotoForAdminAsync(id, photoId, cancellationToken) ?? throw ServiceDisputeErrors.DisputePhotoNotFound();
        SetNoStore();
        return File(photo.Content, photo.ContentType, photo.FileName);
    }

    [HttpGet("ai-settings")]
    [FeatureGate(FeatureFlags.ServiceDisputeAiTriage)]
    [ProducesResponseType(typeof(ServiceDisputeAiSettingsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<ServiceDisputeAiSettingsDto>> GetAiSettings(CancellationToken cancellationToken)
    {
        SetNoStore();
        return Ok(ServiceDisputeAiSettingsDto.From(await aiSettings.GetAsync(cancellationToken), paymentOptions.Value.DisputeAiReviewHours));
    }

    [HttpPut("ai-settings")]
    [FeatureGate(FeatureFlags.ServiceDisputeAiTriage)]
    [ProducesResponseType(typeof(ServiceDisputeAiSettingsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ServiceDisputeAiSettingsDto>> UpdateAiSettings(
        [FromBody] UpdateServiceDisputeAiSettingsBody body,
        CancellationToken cancellationToken)
    {
        var view = await aiSettings.UpdateAsync(body.ToPolicy(), ActorUserId(), cancellationToken);
        SetNoStore();
        return Ok(ServiceDisputeAiSettingsDto.From(view, paymentOptions.Value.DisputeAiReviewHours));
    }

    private static AdminServiceDisputeView ParseView(string? view) => view?.Trim() switch
    {
        "to_decide" => AdminServiceDisputeView.ToDecide,
        "ai" => AdminServiceDisputeView.Ai,
        "awaiting_supplier" => AdminServiceDisputeView.AwaitingSupplier,
        _ => AdminServiceDisputeView.All,
    };

    private string ActorUserId() =>
        User.GetUserId() ?? throw new UnauthorizedAccessException("Admin without subject claim");

    private void SetNoStore() => Response.Headers.CacheControl = "private, no-store";
}
