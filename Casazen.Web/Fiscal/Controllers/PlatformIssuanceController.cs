using System.ComponentModel.DataAnnotations;
using Casazen.Core.Features;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/admin/platform-issuance")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
[FeatureGate(FeatureFlags.StaffConsole)]
[FeatureGate(FeatureFlags.PlatformFiscalAutomation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(256 * 1024)]
public sealed class PlatformIssuanceController(PlatformInvoiceDraftService drafts, PlatformInvoiceDispatch dispatch) : ControllerBase
{
    [HttpGet("draft")]
    public Task<ActionResult<PlatformDraftView>> Draft([FromQuery] Guid? id, [FromQuery] Guid? creditForId, [FromQuery] Guid? orgId, CancellationToken ct) =>
        ReadAsync(() => drafts.GetAsync(id, creditForId, orgId, ct));

    [HttpPost("preview")]
    public Task<ActionResult<PlatformDraftView>> Preview([FromBody] PlatformDraft request, CancellationToken ct) =>
        ReadAsync(() => drafts.PreviewAsync(request, ct));

    [HttpPut("draft")]
    public async Task<ActionResult<PlatformDraftView>> Save([FromBody] PlatformDraft request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } actor) return Forbid();
        return await ReadAsync(() => drafts.SaveAsync(request, actor, ct));
    }

    private async Task<ActionResult<PlatformDraftView>> ReadAsync(Func<Task<PlatformDraftView>> read)
    {
        try { return await read(); }
        catch (KeyNotFoundException) { return NotFound(); }
    }

    [HttpPost("issue")]
    [FeatureGate(FeatureFlags.SdiSubmission)]
    public async Task<IActionResult> Issue([FromBody] PlatformIssue request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } actor) return Forbid();
        try { await drafts.IssueAsync(request, actor, ct); }
        catch (KeyNotFoundException) { return NotFound(); }
        return Accepted();
    }

    [HttpPost("{id:guid}/retry")]
    [FeatureGate(FeatureFlags.SdiSubmission)]
    public async Task<IActionResult> Retry(Guid id, CancellationToken ct)
    {
        if (User.GetUserId() is not { } actor) return Forbid();
        await dispatch.RetryAsync(id, actor, ct);
        return Accepted();
    }

    [HttpPost("{id:guid}/refresh")]
    public async Task<IActionResult> Refresh(Guid id, CancellationToken ct)
    {
        await dispatch.RefreshAsync(id, ct);
        return NoContent();
    }

    [HttpGet("{id:guid}/receipt")]
    public async Task<IActionResult> Report(Guid id, CancellationToken ct) =>
        File(await dispatch.ReportAsync(id, ct), "application/json", $"openapi-{id:N}.json");

    public sealed record StorageConfirmation(bool Confirm);
    public sealed record StorageRefresh(Guid? Id = null);

    [HttpGet("{id:guid}/storage")]
    public Task<PlatformStorageView> Storage(Guid id, CancellationToken ct) =>
        dispatch.StorageAsync(id, ct);

    [HttpPost("{id:guid}/storage")]
    [FeatureGate(FeatureFlags.SdiSubmission)]
    public async Task<ActionResult<PlatformStorageView>> Deposit(Guid id, [FromBody] StorageConfirmation request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } actor) return Forbid();
        return await dispatch.DepositAsync(id, request.Confirm, actor, ct);
    }

    [HttpPost("{id:guid}/storage/refresh")]
    public async Task<ActionResult<PlatformStorageView>> RefreshStorage(Guid id, [FromBody] StorageRefresh? request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } actor) return Forbid();
        return await dispatch.RefreshStorageAsync(id, request?.Id, actor, ct);
    }

    public sealed record ExternalPreservation([Required, MaxLength(200)] string Reference);

    [HttpPost("{id:guid}/preservation")]
    public async Task<IActionResult> Preserve(Guid id, [FromBody] ExternalPreservation request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } actor) return Forbid();
        await dispatch.RecordPreservationAsync(id, request.Reference, actor, ct);
        return NoContent();
    }
}
