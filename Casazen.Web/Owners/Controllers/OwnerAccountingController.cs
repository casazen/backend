using System.Globalization;
using System.Text;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.OwnerPortal;
using Casazen.Web.Infrastructure;
using Casazen.Web.Owners.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// The owner ledger and the month-end close of an agency (E06/F05/US02/T02, NF-25, NF-110): posting a month, its readiness, the statement versions with
/// their lines, the approval (<c>agency.statement.manage</c>) and the publication (<c>agency.statement.publish</c>), the close reconciled to the paid wires
/// (a waiver needs <c>agency.owner.financial.manage</c>), the legal hold, the evidence, the charges, the exchange rates and the manual corrections.
/// </summary>
/// <remarks>
/// The owner accounting is a whole-org function: a caller restricted to some properties (a collaborator «Solo alcuni», an account outside the org team) is
/// refused (403) even with the permission, since an owner's ledger spans properties it does not reach.
/// </remarks>
[ApiController]
[Route("api/owner-accounting")]
[Authorize(Policy = CasazenPolicies.AgencyStatementView)]
public class OwnerAccountingController(
    IOwnerAccountingService accounting,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver,
    IAuthorizationService authorizationService) : ControllerBase
{
    /// <summary>Posts the ledger lines of the month from its sources (idempotent). 422 <c>owner_period_invalid</c>.</summary>
    [HttpPost("periods/{year:int}/{month:int}/post")]
    [Authorize(Policy = CasazenPolicies.AgencyStatementManage)]
    [ProducesResponseType(typeof(OwnerPostingResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<OwnerPostingResult>> Post(int year, int month)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(await accounting.PostPeriodAsync(orgId, year, month, User.GetUserId(), HttpContext.RequestAborted));
    }

    [HttpGet("periods/{year:int}/{month:int}/readiness")]
    [ProducesResponseType(typeof(OwnerCloseReadiness), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<OwnerCloseReadiness>> Readiness(int year, int month)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(await accounting.GetReadinessAsync(orgId, year, month, HttpContext.RequestAborted));
    }

    /// <summary>
    /// The reconciliation of the month (E13/F01/US03/T02, acceptance step C1): one row for each channel and currency with the stays and the gross posted in the owner ledgers, the
    /// commissions of the portals split by where they come from (the portal's data or a rule of the agency), the payout the portal is expected to have made and the one the payment
    /// ledger records, and their difference; the published statements against the ledger in each statement currency; and every difference listed by its stay, its entry or its
    /// statement with its reason. Read only: a difference blocks nothing, the agency decides. The whole org only (403 otherwise). 422 <c>owner_period_invalid</c>.
    /// </summary>
    [HttpGet("periods/{year:int}/{month:int}/reconciliation")]
    [PrivateAnswer]
    [ProducesResponseType(typeof(OwnerReconciliation), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<OwnerReconciliation>> Reconciliation(int year, int month, [FromServices] IOwnerReconciliationService reconciliation)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(await reconciliation.GetAsync(orgId, year, month, HttpContext.RequestAborted));
    }

    [HttpPost("periods/{year:int}/{month:int}/owners/{ownerId:guid}/versions")]
    [Authorize(Policy = CasazenPolicies.AgencyStatementManage)]
    [ProducesResponseType(typeof(OwnerStatementVersionDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<OwnerStatementVersionDto>> Generate(int year, int month, Guid ownerId)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var version = await accounting.GenerateVersionAsync(orgId, ownerId, year, month, User.GetUserId(), HttpContext.RequestAborted);
        return CreatedAtAction(nameof(Version), new { versionId = version.Id }, OwnerStatementVersionDto.From(version));
    }

    [HttpGet("periods/{year:int}/{month:int}/owners/{ownerId:guid}/versions")]
    [ProducesResponseType(typeof(List<OwnerStatementVersionDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<List<OwnerStatementVersionDto>>> Versions(int year, int month, Guid ownerId)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var versions = await accounting.ListVersionsAsync(orgId, ownerId, year, month, HttpContext.RequestAborted);
        return Ok(versions.Select(OwnerStatementVersionDto.From).ToList());
    }

    /// <summary>
    /// A version with the ledger lines it is made of, each with its source, and the tourist tax box of the statement with its amounts (<c>touristTax</c>, FIX/RES-OWNERS): one
    /// row for each stay whose tax the agency collects, for information only and never in a total, the very rows the owner portal shows for the same version (both are read
    /// from <see cref="IOwnerStatementDocuments.GetContentAsync"/>, the one source of the PDF, the CSV and the portal). The whole org only (403 otherwise), as every action here;
    /// 404 for a version of another organization; 409 <c>owner_ledger_immutable</c> when the lines of the version no longer give the totals it stores (no file shows a wrong net,
    /// and neither does this box).
    /// </summary>
    [HttpGet("versions/{versionId:guid}")]
    [ProducesResponseType(typeof(OwnerStatementVersionDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<OwnerStatementVersionDetailDto>> Version(Guid versionId, [FromServices] IOwnerStatementDocuments files)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var detail = await accounting.GetVersionAsync(orgId, versionId, HttpContext.RequestAborted);
        var content = await files.GetContentAsync(orgId, versionId, null, HttpContext.RequestAborted);
        return Ok(new OwnerStatementVersionDetailDto(
            OwnerStatementVersionDto.From(detail.Version),
            detail.Entries.Select(OwnerLedgerEntryDto.From).ToList(),
            content.TouristTax.Select(OwnerPortalTouristTaxDto.From).ToList()));
    }

    [HttpPost("versions/{versionId:guid}/approve")]
    [Authorize(Policy = CasazenPolicies.AgencyStatementManage)]
    [ProducesResponseType(typeof(OwnerStatementVersionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<OwnerStatementVersionDto>> Approve(Guid versionId)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(OwnerStatementVersionDto.From(await accounting.ApproveVersionAsync(orgId, versionId, User.GetUserId(), HttpContext.RequestAborted)));
    }

    [HttpPost("versions/{versionId:guid}/publish")]
    [Authorize(Policy = CasazenPolicies.AgencyStatementPublish)]
    [ProducesResponseType(typeof(OwnerStatementVersionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<OwnerStatementVersionDto>> Publish(Guid versionId)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(OwnerStatementVersionDto.From(await accounting.PublishVersionAsync(orgId, versionId, User.GetUserId(), HttpContext.RequestAborted)));
    }

    [HttpGet("versions/{versionId:guid}/notice")]
    [FeatureGate(FeatureFlags.DashboardTodayCards)]
    [ProducesResponseType(typeof(OwnerStatementNotice), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OwnerStatementNotice>> Notice(Guid versionId, [FromServices] IOwnerStatementDocuments files)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(await files.GetNoticeAsync(orgId, versionId, HttpContext.RequestAborted));
    }

    [HttpPost("versions/{versionId:guid}/notice")]
    [FeatureGate(FeatureFlags.DashboardTodayCards)]
    [Authorize(Policy = CasazenPolicies.AgencyStatementPublish)]
    [ProducesResponseType(typeof(OwnerStatementNoticeResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OwnerStatementNoticeResultDto>> ResendNotice(
        Guid versionId, [FromBody] ResendOwnerStatementNoticeRequest request, [FromServices] IOwnerStatementDocuments files)
    {
        if (await OrgAsync() is not { } orgId || User.GetUserId() is not { } userId)
            return Forbid();
        var outcome = await files.ResendNoticeAsync(orgId, versionId, request.Message, userId, HttpContext.RequestAborted);
        return Ok(OwnerStatementNoticeResultDto.From(outcome));
    }

    [HttpGet("versions/{versionId:guid}/published")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Published(Guid versionId)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var version = (await accounting.GetVersionAsync(orgId, versionId, HttpContext.RequestAborted)).Version;
        if (version.PublishedSnapshot is null)
        {
            throw new NotFoundException($"Owner statement version {versionId} is not published")
            {
                Code = OwnerAccountingErrors.VersionNotPublished,
                MessageKey = "OwnerStatementNotPublished",
            };
        }

        var name = string.Create(CultureInfo.InvariantCulture, $"rendiconto-{version.PeriodYear:D4}-{version.PeriodMonth:D2}-v{version.VersionNumber}-{version.Id:N}.json");
        return File(Encoding.UTF8.GetBytes(version.PublishedSnapshot), "application/json", name);
    }

    /// <summary>
    /// The PDF of a version (E13/F01/US02/T01): the stored file of a published version, exactly what the owner downloads, otherwise built from the lines of the version
    /// (a draft carries the watermark of a draft). The whole org only, as every action here: a caller restricted to some properties is refused (403) before anything
    /// is read. <c>lang=en</c> asks for English (Italian by default, no language is kept for an owner yet; a stored file keeps the language it was published in). 404
    /// <c>owner_statement_version_not_found</c> for a version of another organization.
    /// </summary>
    [HttpGet("versions/{versionId:guid}/pdf")]
    [PrivateAnswer]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> VersionPdf(Guid versionId, [FromQuery] string? lang, [FromServices] IOwnerStatementDocuments files)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var file = await files.GetPdfAsync(orgId, versionId, lang, HttpContext.RequestAborted);
        return File(file.Content, file.ContentType, file.FileName);
    }

    /// <summary>
    /// The CSV of a version (E13/F01/US02/T01): the same lines, totals and tourist tax box as the PDF, written by the one CSV writer (UTF-8 with a BOM, <c>;</c>, a decimal
    /// comma). The whole org only (403 otherwise); 404 <c>owner_statement_version_not_found</c> for a version of another organization.
    /// </summary>
    [HttpGet("versions/{versionId:guid}/csv")]
    [PrivateAnswer]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> VersionCsv(Guid versionId, [FromQuery] string? lang, [FromServices] IOwnerStatementDocuments files)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var file = await files.GetCsvAsync(orgId, versionId, lang, HttpContext.RequestAborted);
        return File(file.Content, file.ContentType, file.FileName);
    }

    [HttpPost("periods/{year:int}/{month:int}/owners/{ownerId:guid}/close")]
    [Authorize(Policy = CasazenPolicies.AgencyStatementManage)]
    [ProducesResponseType(typeof(OwnerClosePeriodDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<OwnerClosePeriodDto>> Close(int year, int month, Guid ownerId, [FromBody] OwnerCloseCommand command)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var mayWaive = (await authorizationService.AuthorizeAsync(User, CasazenPolicies.AgencyOwnerFinancialManage)).Succeeded;
        var row = await accounting.CloseAsync(orgId, ownerId, year, month, command, mayWaive, User.GetUserId(), HttpContext.RequestAborted);
        return Ok(OwnerClosePeriodDto.From(row));
    }

    /// <summary>
    /// One step of the month-end for every owner of the month, or the ones listed (E13/F01/US03/T01): <c>{ action: post|generate|approve|publish|close, ownerIds? }</c>. The
    /// permission is the one of the single operation: <c>agency.statement.publish</c> for the publication, <c>agency.statement.manage</c> for every other step. Each owner is its own
    /// transaction and its own result <c>{ ownerId, ok, code?, unchanged, issues?, details? }</c>: a run never answers «all done» while one owner failed (<c>allDone</c>), a flagged
    /// version is never approved (it is skipped with its blocking <c>issues</c>), the close never waives a difference, and running a step twice changes nothing more
    /// (<c>unchanged</c>). Up to <see cref="OwnerBulk.SyncMaxOwners"/> owners it answers 200 with the results; for more it queues a background job and answers 202 with its
    /// <c>jobId</c> and the progress to read at <c>…/bulk/{jobId}</c>. An empty <c>ownerIds</c> is 422 <c>owner_bulk_owners_empty</c>, never «everyone»; with no list on a month in
    /// which the readiness knows no owner the answer is 200 with no row (<c>total</c> 0). The whole org only (403
    /// otherwise). 422 <c>owner_bulk_action_invalid</c>, <c>owner_bulk_too_many_owners</c>, <c>owner_period_invalid</c>; 409 <c>owner_period_not_ended</c> for a close of a month that is
    /// not over.
    /// </summary>
    [HttpPost("periods/{year:int}/{month:int}/bulk")]
    [ProducesResponseType(typeof(OwnerBulkRun), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OwnerBulkRun), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<OwnerBulkRun>> Bulk(int year, int month, [FromBody] OwnerBulkRequest request, [FromServices] IOwnerBulkJobs jobs)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();

        var policy = request.Action == OwnerBulkAction.Publish ? CasazenPolicies.AgencyStatementPublish : CasazenPolicies.AgencyStatementManage;
        if (!(await authorizationService.AuthorizeAsync(User, policy)).Succeeded)
            return Forbid();
        if (request.Action is not { } action)
            throw new DomainRuleException(OwnerAccountingErrors.BulkActionInvalid, "OwnerBulkActionInvalid");

        var ct = HttpContext.RequestAborted;
        var owners = await accounting.ResolveBulkOwnersAsync(orgId, year, month, action, request.OwnerIds, ct);

        if (owners.Count == 0)
            return Ok(new OwnerBulkRun(null, action, year, month, OwnerBulkRunStatus.Completed, 0, []));

        var userId = User.GetUserId();
        if (owners.Count > OwnerBulk.SyncMaxOwners)
        {
            var jobId = jobs.Enqueue(orgId, year, month, action, owners, userId);
            return AcceptedAtAction(nameof(BulkRun), new { year, month, jobId }, new OwnerBulkRun(jobId, action, year, month, OwnerBulkRunStatus.Queued, owners.Count, []));
        }

        var rows = await accounting.RunBulkAsync(orgId, year, month, action, owners, userId, null, ct);
        return Ok(new OwnerBulkRun(null, action, year, month, OwnerBulkRunStatus.Completed, owners.Count, rows));
    }

    /// <summary>
    /// How far a bulk run is (E13/F01/US03/T01): its status (<c>Queued</c>, <c>Running</c>, <c>Completed</c> or <c>Failed</c>), how many owners it was asked for, and the results of
    /// the ones answered so far. 404 <c>owner_bulk_job_not_found</c> for a run of another org, of another month, one that does not exist or that has expired (the job keeps its
    /// progress as long as Hangfire keeps the job).
    /// </summary>
    [HttpGet("periods/{year:int}/{month:int}/bulk/{jobId}")]
    [PrivateAnswer]
    [ProducesResponseType(typeof(OwnerBulkRun), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OwnerBulkRun>> BulkRun(int year, int month, string jobId, [FromServices] IOwnerBulkJobs jobs)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();

        var run = await jobs.GetAsync(orgId, jobId, HttpContext.RequestAborted);
        if (run is null || run.Year != year || run.Month != month)
        {
            throw new NotFoundException($"Owner bulk run {jobId} was not found")
            {
                Code = OwnerAccountingErrors.BulkJobNotFound,
                MessageKey = "OwnerBulkJobNotFound",
            };
        }

        return Ok(run);
    }

    [HttpPost("periods/{year:int}/{month:int}/owners/{ownerId:guid}/legal-hold")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(typeof(OwnerClosePeriodDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<OwnerClosePeriodDto>> LegalHold(int year, int month, Guid ownerId, [FromBody] OwnerLegalHoldRequest request)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var row = await accounting.SetLegalHoldAsync(orgId, ownerId, year, month, request.Hold, request.Reason, User.GetUserId(), HttpContext.RequestAborted);
        return Ok(OwnerClosePeriodDto.From(row));
    }

    [HttpGet("periods/{year:int}/{month:int}/owners/{ownerId:guid}/evidence")]
    [ProducesResponseType(typeof(OwnerAccountingEvidenceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OwnerAccountingEvidenceDto>> Evidence(int year, int month, Guid ownerId)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var evidence = await accounting.ExportEvidenceAsync(orgId, ownerId, year, month, HttpContext.RequestAborted);
        return Ok(OwnerAccountingEvidenceDto.From(evidence));
    }

    [HttpGet("charges")]
    [ProducesResponseType(typeof(List<OwnerChargeDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<OwnerChargeDto>>> Charges([FromQuery] Guid? propertyId)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok((await accounting.ListChargesAsync(orgId, propertyId, HttpContext.RequestAborted)).Select(OwnerChargeDto.From).ToList());
    }

    [HttpPost("charges")]
    [Authorize(Policy = CasazenPolicies.AgencyStatementManage)]
    [ProducesResponseType(typeof(OwnerChargeDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<OwnerChargeDto>> CreateCharge([FromBody] OwnerChargeCommand command)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var charge = await accounting.CreateChargeAsync(orgId, command, User.GetUserId(), HttpContext.RequestAborted);
        return CreatedAtAction(nameof(Charges), new { propertyId = charge.PropertyId }, OwnerChargeDto.From(charge));
    }

    [HttpPost("charges/{chargeId:guid}/approve")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(typeof(OwnerChargeDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<OwnerChargeDto>> ApproveCharge(Guid chargeId)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(OwnerChargeDto.From(await accounting.ApproveChargeAsync(orgId, chargeId, User.GetUserId(), HttpContext.RequestAborted)));
    }

    [HttpPost("charges/{chargeId:guid}/cancel")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(typeof(OwnerChargeDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<OwnerChargeDto>> CancelCharge(Guid chargeId)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(OwnerChargeDto.From(await accounting.CancelChargeAsync(orgId, chargeId, User.GetUserId(), HttpContext.RequestAborted)));
    }

    [HttpGet("fx-rates")]
    [ProducesResponseType(typeof(List<OwnerFxRateDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<OwnerFxRateDto>>> FxRates()
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok((await accounting.ListFxRatesAsync(orgId, HttpContext.RequestAborted)).Select(OwnerFxRateDto.From).ToList());
    }

    [HttpPost("fx-rates")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(typeof(OwnerFxRateDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<OwnerFxRateDto>> AddFxRate([FromBody] OwnerFxRateCommand command)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var rate = await accounting.AddFxRateAsync(orgId, command, User.GetUserId(), HttpContext.RequestAborted);
        return CreatedAtAction(nameof(FxRates), new { }, OwnerFxRateDto.From(rate));
    }

    [HttpPost("corrections")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(typeof(OwnerLedgerEntryDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<OwnerLedgerEntryDto>> Correct([FromBody] OwnerCorrectionCommand command)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var entry = await accounting.PostCorrectionAsync(orgId, command, User.GetUserId(), HttpContext.RequestAborted);
        return StatusCode(StatusCodes.Status201Created, OwnerLedgerEntryDto.From(entry));
    }

    [HttpGet("versions/{versionId:guid}/external-documents")]
    [ProducesResponseType(typeof(List<OwnerExternalDocumentDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<List<OwnerExternalDocumentDto>>> ExternalDocuments(Guid versionId)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var references = await accounting.ListExternalDocumentsAsync(orgId, versionId, HttpContext.RequestAborted);
        return Ok(references.Select(OwnerExternalDocumentDto.From).ToList());
    }

    /// <summary>
    /// Links an approved or published version to the invoice the agency's external system issued: CasaZen keeps the link, never an amount, a number or a
    /// submission state of its own. 422 <c>owner_external_document_invalid</c> (with the <c>field</c>), <c>owner_statement_not_approved</c>; 409
    /// <c>owner_external_document_duplicate</c>.
    /// </summary>
    [HttpPost("versions/{versionId:guid}/external-documents")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(typeof(OwnerExternalDocumentDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<OwnerExternalDocumentDto>> AddExternalDocument(Guid versionId, [FromBody] OwnerExternalDocumentCommand command)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var reference = await accounting.AddExternalDocumentAsync(orgId, versionId, command, User.GetUserId(), HttpContext.RequestAborted);
        return CreatedAtAction(nameof(ExternalDocuments), new { versionId }, OwnerExternalDocumentDto.From(reference));
    }

    [HttpPost("external-documents/{referenceId:guid}/verify")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(typeof(OwnerExternalDocumentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<OwnerExternalDocumentDto>> VerifyExternalDocument(Guid referenceId)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(OwnerExternalDocumentDto.From(await accounting.VerifyExternalDocumentAsync(orgId, referenceId, User.GetUserId(), HttpContext.RequestAborted)));
    }

    [HttpPost("external-documents/{referenceId:guid}/remove")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(typeof(OwnerExternalDocumentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<OwnerExternalDocumentDto>> RemoveExternalDocument(Guid referenceId, [FromBody] OwnerExternalDocumentRemoval request)
    {
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var reference = await accounting.RemoveExternalDocumentAsync(orgId, referenceId, request.Reason, User.GetUserId(), HttpContext.RequestAborted);
        return Ok(OwnerExternalDocumentDto.From(reference));
    }

    private Task<Guid?> OrgAsync() =>
        HostCallerResolver.OrgWideAsync(User, orgContextResolver, hostScopeResolver, HttpContext.RequestAborted);
}

public sealed record OwnerBulkRequest(OwnerBulkAction? Action, List<Guid>? OwnerIds);

public sealed record OwnerExternalDocumentRemoval(string? Reason);

public sealed record OwnerExternalDocumentDto(
    Guid Id,
    Guid StatementVersionId,
    Guid OwnerId,
    string Provider,
    string ExternalId,
    string ExternalNumber,
    DateOnly ExternalDate,
    string? DocumentUrl,
    string? DocumentSha256,
    OwnerExternalDocumentStatus Status,
    DateTime? VerifiedAt,
    string? VerifiedByUserId,
    DateTime? RemovedAt,
    string? RemovedByUserId,
    string? RemovalReason,
    DateTime CreatedAt,
    string? CreatedByUserId)
{
    public static OwnerExternalDocumentDto From(OwnerExternalDocumentReference r) => new(
        r.Id, r.OwnerStatementVersionId, r.PropertyOwnerId, r.Provider, r.ExternalId, r.ExternalNumber, r.ExternalDate, r.DocumentUrl, r.DocumentSha256,
        r.Status, r.VerifiedAt, r.VerifiedByUserId, r.RemovedAt, r.RemovedByUserId, r.RemovalReason, r.CreatedAt, r.CreatedByUserId);
}

public sealed record OwnerLegalHoldRequest(bool Hold, string? Reason);

public sealed record OwnerLedgerEntryDto(
    Guid Id,
    Guid OwnerId,
    Guid? PropertyId,
    OwnerLedgerEntryType Type,
    OwnerLedgerSourceType Source,
    Guid? SourceId,
    string? SourceReference,
    Guid? SourceDocumentId,
    string? AttachmentReference,
    DateOnly ServiceDate,
    DateOnly RecognitionDate,
    DateOnly? PaymentDate,
    int Year,
    int Month,
    Guid? OwnershipId,
    decimal SharePercent,
    string OriginalCurrency,
    decimal SourceAmount,
    decimal OriginalAmount,
    string StatementCurrency,
    decimal FxRate,
    string? FxSource,
    DateOnly? FxDate,
    string? TaxCode,
    string? RuleVersion,
    decimal Amount,
    Guid? ReversesEntryId,
    string? Description,
    DateTime PostedAt,
    bool Informational)
{
    public static OwnerLedgerEntryDto From(OwnerLedgerEntry e) => new(
        e.Id, e.PropertyOwnerId, e.PropertyId, e.EntryType, e.SourceType, e.SourceId, e.SourceReference, e.SourceDocumentId, e.AttachmentReference,
        e.ServiceDate, e.RecognitionDate, e.PaymentDate, e.PeriodYear, e.PeriodMonth, e.PropertyOwnershipId, e.SharePercent, e.OriginalCurrency,
        e.SourceAmount, e.OriginalAmount, e.StatementCurrency, e.FxRate, e.FxSource, e.FxDate, e.TaxCode, e.RuleVersion, e.Amount, e.ReversesEntryId,
        e.Description, e.PostedAt, !OwnerLedgerBalance.Counts(e.EntryType));
}

public sealed record OwnerStatementVersionDto(
    Guid Id,
    Guid OwnerId,
    int Year,
    int Month,
    int Version,
    OwnerStatementVersionStatus Status,
    string Currency,
    DateTime CutoffAt,
    decimal OpeningBalance,
    decimal Revenue,
    decimal ChannelFees,
    decimal Commission,
    decimal Charges,
    decimal Payments,
    decimal Corrections,
    decimal ClosingBalance,
    int EntryCount,
    string EntriesSha256,
    string? IssuesJson,
    DateTime? ApprovedAt,
    string? ApprovedByUserId,
    DateTime? PublishedAt,
    string? PublishedByUserId,
    string? PublishedSha256,
    Guid? SupersedesVersionId,
    Guid? SupersededByVersionId,
    DateTime CreatedAt)
{
    public static OwnerStatementVersionDto From(OwnerStatementVersion v) => new(
        v.Id, v.PropertyOwnerId, v.PeriodYear, v.PeriodMonth, v.VersionNumber, v.Status, v.Currency, v.CutoffAt, v.OpeningBalance, v.Revenue, v.ChannelFees,
        v.Commission, v.Charges, v.Payments, v.Corrections, v.ClosingBalance, v.EntryCount, v.EntriesSha256, v.IssuesJson, v.ApprovedAt, v.ApprovedByUserId,
        v.PublishedAt, v.PublishedByUserId, v.PublishedSha256, v.SupersedesVersionId, v.SupersededByVersionId, v.CreatedAt);
}

public sealed record OwnerStatementVersionDetailDto(
    OwnerStatementVersionDto Version,
    IReadOnlyList<OwnerLedgerEntryDto> Entries,
    IReadOnlyList<OwnerPortalTouristTaxDto> TouristTax);

public sealed record OwnerClosePeriodDto(
    Guid OwnerId,
    int Year,
    int Month,
    OwnerClosePeriodStatus Status,
    bool IsDirty,
    DateTime? ClosedAt,
    string? ClosedByUserId,
    Guid? ClosedVersionId,
    decimal? DueAmount,
    decimal? PaidAmount,
    decimal? Difference,
    string? WaiverReason,
    string? WaivedByUserId,
    DateTime? WaivedAt,
    string? RetentionJurisdiction,
    int? RetentionYears,
    DateOnly? RetainUntil,
    bool LegalHold,
    string? LegalHoldReason,
    DateTime? LegalHoldAt)
{
    public static OwnerClosePeriodDto From(OwnerClosePeriod p) => new(
        p.PropertyOwnerId, p.PeriodYear, p.PeriodMonth, p.Status, p.IsDirty, p.ClosedAt, p.ClosedByUserId, p.ClosedVersionId, p.DueAmount, p.PaidAmount,
        p.Difference, p.WaiverReason, p.WaivedByUserId, p.WaivedAt, p.RetentionJurisdiction, p.RetentionYears, p.RetainUntil, p.LegalHold, p.LegalHoldReason,
        p.LegalHoldAt);
}

public sealed record OwnerChargeDto(
    Guid Id,
    Guid PropertyId,
    Guid? OwnerId,
    OwnerChargeKind Kind,
    OwnerChargeRecurrence Recurrence,
    string Description,
    decimal Amount,
    string Currency,
    DateOnly EffectiveFrom,
    DateOnly? EffectiveTo,
    string? AttachmentReference,
    OwnerChargeStatus Status,
    DateTime? ApprovedAt,
    string? ApprovedByUserId,
    DateTime? CancelledAt,
    DateTime CreatedAt,
    decimal? VatPercent = null,
    Guid? BookingId = null)
{
    public static OwnerChargeDto From(OwnerCharge c) => new(
        c.Id, c.PropertyId, c.PropertyOwnerId, c.Kind, c.Recurrence, c.Description, c.Amount, c.Currency, c.EffectiveFrom, c.EffectiveTo,
        c.AttachmentReference, c.Status, c.ApprovedAt, c.ApprovedByUserId, c.CancelledAt, c.CreatedAt, c.VatPercent, c.BookingId);
}

public sealed record OwnerFxRateDto(Guid Id, string BaseCurrency, string QuoteCurrency, DateOnly RateDate, decimal Rate, string Source, DateTime CreatedAt)
{
    public static OwnerFxRateDto From(OwnerFxRate r) => new(r.Id, r.BaseCurrency, r.QuoteCurrency, r.RateDate, r.Rate, r.Source, r.CreatedAt);
}

public sealed record OwnerPublishedFileDto(Guid VersionId, int Version, string Sha256, string Content);

public sealed record OwnerAccountingEvidenceDto(
    Guid OwnerId,
    int Year,
    int Month,
    OwnerClosePeriodDto? Period,
    IReadOnlyList<OwnerStatementVersionDto> Versions,
    IReadOnlyList<OwnerPublishedFileDto> PublishedFiles,
    IReadOnlyList<OwnerLedgerEntryDto> Entries,
    IReadOnlyList<OwnerChargeDto> Charges)
{
    public static OwnerAccountingEvidenceDto From(OwnerAccountingEvidence e) => new(
        e.OwnerId,
        e.Year,
        e.Month,
        e.Period is null ? null : OwnerClosePeriodDto.From(e.Period),
        e.Versions.Select(OwnerStatementVersionDto.From).ToList(),
        e.Versions.Where(v => v.PublishedSnapshot is not null && v.PublishedSha256 is not null)
            .Select(v => new OwnerPublishedFileDto(v.Id, v.VersionNumber, v.PublishedSha256!, v.PublishedSnapshot!))
            .ToList(),
        e.Entries.Select(OwnerLedgerEntryDto.From).ToList(),
        e.Charges.Select(OwnerChargeDto.From).ToList());
}
