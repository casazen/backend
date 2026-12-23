using System.ComponentModel.DataAnnotations;
using Casazen.Core.Features;
using Casazen.Core.Fiscal;
using Casazen.Core.Services;
using Casazen.Infrastructure.Fiscal.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs;
using Casazen.Web.DTOs.Admin;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// E-invoicing queue of the CasaZen SaaS invoices (PL-13, A1-08), for the platform admin. Without an SDI provider every
/// paid invoice is <c>manual_required</c>: the admin issues the e-invoice by hand (docs/documentazione-tecnica.md#9-pagamenti-fiscalità-e-abbonamenti) and records
/// it here. Invoices flagged by <c>taxReviewReason</c> need a check before issuing.
/// </summary>
[ApiController]
[Route("api/admin/platform-invoices")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class AdminPlatformInvoicesController(
    IPlatformInvoiceService platformInvoices,
    ILogger<AdminPlatformInvoicesController> logger) : ControllerBase
{
    private const int MaxPageSize = 100;

    [HttpGet]
    [ProducesResponseType(typeof(PagedResultDto<PlatformInvoiceAdminDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PagedResultDto<PlatformInvoiceAdminDto>>> List(
        [FromQuery] string? sdiStatus = null,
        [FromQuery] bool? taxReview = null,
        [FromQuery] Guid? orgId = null,
        [FromQuery, MaxLength(200)] string? search = null,
        [FromQuery] string? origin = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? state = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(state) && !PlatformInvoiceStates.All.Contains(state))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "PlatformInvoiceSdiStatusUnknown");
        if (!string.IsNullOrWhiteSpace(sdiStatus) && !PlatformInvoiceSdiStatuses.All.Contains(sdiStatus))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "PlatformInvoiceSdiStatusUnknown");
        if (!string.IsNullOrWhiteSpace(origin) && !PlatformInvoiceOrigins.All.Contains(origin))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "PlatformInvoiceOriginUnknown");

        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        page = Math.Max(page, 1);

        var result = await platformInvoices.ListAsync(sdiStatus, taxReview, page, pageSize, orgId, search, cancellationToken, origin, state);
        var names = await platformInvoices.ActorNamesAsync(result.Items, cancellationToken);
        return Ok(new PagedResultDto<PlatformInvoiceAdminDto>
        {
            Items = result.Items.Select(i => PlatformInvoiceAdminDto.From(i, names)).ToList(),
            TotalCount = result.TotalCount,
            Page = page,
            PageSize = pageSize,
        });
    }

    [HttpGet("counts")]
    [FeatureGate(FeatureFlags.StaffConsole)]
    [ProducesResponseType(typeof(PlatformInvoiceCounts), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PlatformInvoiceCounts>> Counts(
        [FromQuery] bool? taxReview = null,
        [FromQuery] Guid? orgId = null,
        [FromQuery, MaxLength(200)] string? search = null,
        [FromQuery] string? origin = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(origin) && !PlatformInvoiceOrigins.All.Contains(origin))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "PlatformInvoiceOriginUnknown");
        return Ok(await platformInvoices.CountAsync(new PlatformInvoiceFilter(orgId, search, origin, taxReview), cancellationToken));
    }

    [HttpGet("sdi-config")]
    [FeatureGate(FeatureFlags.StaffConsole)]
    public ActionResult<PlatformInvoiceSdiConfigDto> GetSdiConfig()
    {
        var name = platformInvoices.SdiProviderName;
        return Ok(new PlatformInvoiceSdiConfigDto(name is not null, name));
    }

    [HttpGet("{id:guid}/sdi-status")]
    [FeatureGate(FeatureFlags.StaffConsole)]
    [ProducesResponseType(typeof(PlatformInvoiceSdiStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<PlatformInvoiceSdiStatusDto>> GetSdiStatus(Guid id, CancellationToken cancellationToken)
    {
        var result = await platformInvoices.GetSdiStatusAsync(id, cancellationToken);
        if (result is null)
            return this.ApiProblem(StatusCodes.Status503ServiceUnavailable, "platform_invoice_sdi_status_unavailable", "PlatformInvoiceSdiStatusUnavailable");

        return Ok(new PlatformInvoiceSdiStatusDto(result.Status.ToString().ToLowerInvariant(), result.ErrorCode));
    }

    [HttpPost("{id:guid}/sdi-submit")]
    [FeatureGate(FeatureFlags.StaffConsole)]
    [RequestSizeLimit(2 * 1024 * 1024)]
    [ProducesResponseType(typeof(PlatformInvoiceAdminDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PlatformInvoiceAdminDto>> Submit(
        Guid id,
        [FromBody] SubmitPlatformInvoiceRequest request,
        CancellationToken cancellationToken)
    {
        var invoice = await platformInvoices.SubmitXmlAsync(id, request.Xml, cancellationToken);
        logger.LogInformation("Admin {ActorId} submitted platform invoice {InvoiceId} to SDI with outcome {Status}", User.GetUserId(), id, invoice.SdiStatus);
        return Ok(PlatformInvoiceAdminDto.From(invoice, await platformInvoices.ActorNamesAsync([invoice], cancellationToken)));
    }

    [HttpPost("{id:guid}/sdi-manual-issued")]
    [ProducesResponseType(typeof(PlatformInvoiceAdminDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PlatformInvoiceAdminDto>> MarkSdiIssuedManually(
        Guid id,
        [FromBody] MarkSdiIssuedManuallyRequest request,
        CancellationToken cancellationToken)
    {
        var reference = request.Reference?.Trim();
        if (string.IsNullOrEmpty(reference) || reference.Length > 255)
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "PlatformInvoiceSdiReferenceInvalid");

        var invoice = await platformInvoices.MarkSdiIssuedManuallyAsync(id, reference, cancellationToken);
        logger.LogInformation("Admin {ActorId} recorded manual issue of platform invoice {InvoiceId}", User.GetUserId(), id);
        return Ok(PlatformInvoiceAdminDto.From(invoice, await platformInvoices.ActorNamesAsync([invoice], cancellationToken)));
    }
}
