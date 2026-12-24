using Casazen.Core.Features;
using Casazen.Core.Identity;
using Casazen.Core.Identity.Contracts;
using Casazen.Infrastructure.CheckIn.Services;
using Casazen.Infrastructure.Identity;
using Casazen.Infrastructure.Identity.Services;
using Casazen.Web.DTOs.Verification;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Casazen.Web.Controllers;

// The operator's workbench: the case with its pictures, a decision taken outside the online check-in (in person, the CasaZen chat, WhatsApp, e-mail),
// pictures received elsewhere, the access code sent or read out, and the register that proves each of these steps. Everything answers 404 while
// FeatureFlags.IdentityOperatorWorkbench is off, before anything is read.
public partial class VerificationController
{
    private const long MaxEvidenceRequestBytes = IdentityReviewEvidenceStore.MaxUploadBytes + 64 * 1024;

    private static readonly Dictionary<string, (int Status, string Resource)> WorkbenchProblems = new(StringComparer.Ordinal)
    {
        [WorkbenchErrors.NotFound] = (StatusCodes.Status404NotFound, "VerificationBookingNotFound"),
        [WorkbenchErrors.StayNotActive] = (StatusCodes.Status409Conflict, "VerificationStayNotActive"),
        [WorkbenchErrors.MethodInvalid] = (StatusCodes.Status400BadRequest, "VerificationMethodInvalid"),
        [WorkbenchErrors.NoteRequired] = (StatusCodes.Status400BadRequest, "VerificationDecisionNoteRequired"),
        [WorkbenchErrors.DocumentRequired] = (StatusCodes.Status400BadRequest, "VerificationDocumentRequired"),
        [WorkbenchErrors.AlreadyApproved] = (StatusCodes.Status409Conflict, "VerificationAlreadyApproved"),
        [WorkbenchErrors.NotRejected] = (StatusCodes.Status409Conflict, "VerificationNotRejected"),
        [WorkbenchErrors.Unavailable] = (StatusCodes.Status409Conflict, "VerificationWorkbenchUnavailable"),
        [WorkbenchErrors.EvidenceInvalid] = (StatusCodes.Status400BadRequest, "VerificationEvidenceInvalid"),
        [WorkbenchErrors.EvidenceTooLarge] = (StatusCodes.Status413PayloadTooLarge, "VerificationEvidenceTooLarge"),
        [WorkbenchErrors.EvidenceType] = (StatusCodes.Status415UnsupportedMediaType, "VerificationEvidenceType"),
        [WorkbenchErrors.WhatsAppUnavailable] = (StatusCodes.Status404NotFound, "VerificationWhatsAppUnavailable"),
        [WorkbenchErrors.MessageInvalid] = (StatusCodes.Status400BadRequest, "VerificationGuestMessageInvalid"),
    };

    private static readonly Dictionary<string, (int Status, string Code, string Resource)> AccessCodeProblems = new(StringComparer.Ordinal)
    {
        [AccessCodeDeliveryStatuses.NotFound] = (StatusCodes.Status404NotFound, WorkbenchErrors.NotFound, "VerificationBookingNotFound"),
        [AccessCodeDeliveryStatuses.NoCode] = (StatusCodes.Status409Conflict, "access_code_missing", "AccessCodeNoCode"),
        [AccessCodeDeliveryStatuses.Hold] = (StatusCodes.Status409Conflict, "access_code_hold", "AccessCodeHold"),
        [AccessCodeDeliveryStatuses.NotVerified] = (StatusCodes.Status409Conflict, "access_code_not_verified", "AccessCodeNotVerified"),
        [AccessCodeDeliveryStatuses.Unavailable] = (StatusCodes.Status409Conflict, "access_code_unavailable", "AccessCodeUnavailableForStay"),
    };

    [HttpGet("{bookingId:guid}/case")]
    [ProducesResponseType(typeof(VerificationCaseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<VerificationCaseDto>> GetCase(
        Guid bookingId,
        [FromServices] IFeatureFlags featureFlags,
        [FromServices] IdentityOperatorWorkbench workbench,
        CancellationToken cancellationToken)
    {
        if (!IdentityReviewEvidenceStore.IsWorkbenchOn(featureFlags))
            return NotFound();

        var userId = GetUserId();
        if (userId == null)
            return Unauthorized();

        var scope = await ResolveScopeAsync(userId);
        if (scope == null)
            return Unauthorized();

        var item = await workbench.GetCaseAsync(scope, bookingId, userId, cancellationToken);
        if (item is null)
            return WorkbenchProblem(WorkbenchErrors.NotFound);

        NeverCached();
        return Ok(VerificationCaseDto.From(item));
    }

    [HttpPost("{bookingId:guid}/decision")]
    [ProducesResponseType(typeof(VerificationWorkbenchDecisionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<VerificationWorkbenchDecisionDto>> Decide(
        Guid bookingId,
        [FromBody] VerificationWorkbenchDecisionRequest request,
        [FromServices] IFeatureFlags featureFlags,
        [FromServices] IdentityOperatorWorkbench workbench,
        CancellationToken cancellationToken)
    {
        if (!IdentityReviewEvidenceStore.IsWorkbenchOn(featureFlags))
            return NotFound();

        var userId = GetUserId();
        if (userId == null)
            return Unauthorized();

        var scope = await ResolveScopeAsync(userId);
        if (scope == null)
            return Unauthorized();

        var result = await workbench.DecideAsync(
            scope,
            bookingId,
            new WorkbenchDecision(request.Approve, request.Method, request.Note, request.Document?.ToDocument(), request.SendAccessCode),
            userId,
            cancellationToken);
        if (result.Error is not null)
            return WorkbenchProblem(result.Error);

        return Ok(new VerificationWorkbenchDecisionDto
        {
            Outcome = request.Approve ? "accept" : "reject",
            AccessCode = AccessCodeDeliveryDto.From(result.AccessCode),
        });
    }

    [HttpPost("{bookingId:guid}/reopen")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Reopen(
        Guid bookingId,
        [FromBody] VerificationReopenRequest request,
        [FromServices] IFeatureFlags featureFlags,
        [FromServices] IdentityOperatorWorkbench workbench,
        CancellationToken cancellationToken)
    {
        if (!IdentityReviewEvidenceStore.IsWorkbenchOn(featureFlags))
            return NotFound();

        var userId = GetUserId();
        if (userId == null)
            return Unauthorized();

        var scope = await ResolveScopeAsync(userId);
        if (scope == null)
            return Unauthorized();

        var result = await workbench.ReopenAsync(scope, bookingId, request.Note, userId, cancellationToken);
        if (result.Error is not null)
            return WorkbenchProblem(result.Error);

        return NoContent();
    }

    [HttpPost("{bookingId:guid}/evidence")]
    [RequestSizeLimit(MaxEvidenceRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxEvidenceRequestBytes)]
    [ProducesResponseType(typeof(IdentityEvidenceItemDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status415UnsupportedMediaType)]
    public async Task<ActionResult<IdentityEvidenceItemDto>> AddEvidence(
        Guid bookingId,
        [FromForm] IFormFile? file,
        [FromForm] string? kind,
        [FromForm] string? source,
        [FromServices] IFeatureFlags featureFlags,
        [FromServices] IdentityOperatorWorkbench workbench,
        CancellationToken cancellationToken)
    {
        if (!IdentityReviewEvidenceStore.IsWorkbenchOn(featureFlags))
            return NotFound();

        var userId = GetUserId();
        if (userId == null)
            return Unauthorized();

        var scope = await ResolveScopeAsync(userId);
        if (scope == null)
            return Unauthorized();

        var parsedKind = IdentityEvidenceKinds.Parse(kind);
        if (parsedKind is null)
            return WorkbenchProblem(WorkbenchErrors.EvidenceInvalid);
        if (file is null || file.Length == 0 || file.Length > IdentityReviewEvidenceStore.MaxUploadBytes)
            return WorkbenchProblem(WorkbenchErrors.EvidenceTooLarge);

        var bytes = new byte[file.Length];
        try
        {
            await using (var stream = file.OpenReadStream())
                await stream.ReadExactlyAsync(bytes, cancellationToken);

            var result = await workbench.AddEvidenceAsync(
                scope, bookingId, parsedKind.Value, source ?? IdentityEvidenceSources.Operator, bytes, userId, cancellationToken);
            if (result.Error is not null)
                return WorkbenchProblem(result.Error);

            return Ok(IdentityEvidenceItemDto.From(result.Item!));
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    [HttpGet("{bookingId:guid}/evidence/whatsapp")]
    [ProducesResponseType(typeof(IReadOnlyList<WhatsAppEvidenceCandidateDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<WhatsAppEvidenceCandidateDto>>> GetWhatsAppEvidenceCandidates(
        Guid bookingId,
        [FromServices] IFeatureFlags featureFlags,
        [FromServices] IdentityOperatorWorkbench workbench,
        CancellationToken cancellationToken)
    {
        if (!IdentityReviewEvidenceStore.IsWorkbenchOn(featureFlags) || !featureFlags.IsEnabled(FeatureFlags.WhatsAppHub))
            return NotFound();

        var userId = GetUserId();
        if (userId == null)
            return Unauthorized();

        var scope = await ResolveScopeAsync(userId);
        if (scope == null)
            return Unauthorized();

        var items = await workbench.WhatsAppAttachmentsAsync(scope, bookingId, cancellationToken);
        if (items is null)
            return WorkbenchProblem(WorkbenchErrors.NotFound);

        return Ok(items.Select(WhatsAppEvidenceCandidateDto.From).ToList());
    }

    [HttpPost("{bookingId:guid}/evidence/whatsapp")]
    [ProducesResponseType(typeof(IdentityEvidenceItemDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IdentityEvidenceItemDto>> AddWhatsAppEvidence(
        Guid bookingId,
        [FromBody] VerificationWhatsAppEvidenceRequest request,
        [FromServices] IFeatureFlags featureFlags,
        [FromServices] IdentityOperatorWorkbench workbench,
        CancellationToken cancellationToken)
    {
        if (!IdentityReviewEvidenceStore.IsWorkbenchOn(featureFlags))
            return NotFound();

        var userId = GetUserId();
        if (userId == null)
            return Unauthorized();

        var scope = await ResolveScopeAsync(userId);
        if (scope == null)
            return Unauthorized();

        var kind = IdentityEvidenceKinds.Parse(request.Kind);
        if (kind is null)
            return WorkbenchProblem(WorkbenchErrors.EvidenceInvalid);

        var result = await workbench.AddWhatsAppEvidenceAsync(scope, bookingId, request.ThreadId, request.MessageId, kind.Value, userId, cancellationToken);
        if (result.Error is not null)
            return WorkbenchProblem(result.Error);

        return Ok(IdentityEvidenceItemDto.From(result.Item!));
    }

    [HttpPost("{bookingId:guid}/message")]
    [ProducesResponseType(typeof(VerificationGuestMessageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<VerificationGuestMessageDto>> MessageGuest(
        Guid bookingId,
        [FromBody] VerificationGuestMessageRequest request,
        [FromServices] IFeatureFlags featureFlags,
        [FromServices] IdentityOperatorWorkbench workbench,
        CancellationToken cancellationToken)
    {
        if (!IdentityReviewEvidenceStore.IsWorkbenchOn(featureFlags))
            return NotFound();

        var userId = GetUserId();
        if (userId == null)
            return Unauthorized();

        var scope = await ResolveScopeAsync(userId);
        if (scope == null)
            return Unauthorized();

        var result = await workbench.MessageGuestAsync(scope, bookingId, request.Text, userId, cancellationToken);
        if (result.Error is not null)
            return WorkbenchProblem(result.Error);

        // No channel is an answer, not an error: the guest has no open chat and no WhatsApp conversation inside Meta's 24 hours, and the operator
        // passes the text on another way.
        return Ok(new VerificationGuestMessageDto { Channels = result.Channels });
    }

    [HttpPost("{bookingId:guid}/access-code/send")]
    [ProducesResponseType(typeof(AccessCodeDeliveryDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AccessCodeDeliveryDto>> SendAccessCode(
        Guid bookingId,
        [FromServices] IFeatureFlags featureFlags,
        [FromServices] IdentityOperatorWorkbench workbench,
        CancellationToken cancellationToken)
    {
        if (!IdentityReviewEvidenceStore.IsWorkbenchOn(featureFlags))
            return NotFound();

        var userId = GetUserId();
        if (userId == null)
            return Unauthorized();

        var scope = await ResolveScopeAsync(userId);
        if (scope == null)
            return Unauthorized();

        var result = await workbench.SendAccessCodeAsync(scope, bookingId, userId, cancellationToken);
        if (AccessCodeProblems.TryGetValue(result.Status, out var problem))
            return this.ApiProblem(problem.Status, problem.Code, problem.Resource);

        // no_channel is an answer, not an error: the operator then reads the code out with reveal.
        return Ok(AccessCodeDeliveryDto.From(result));
    }

    [HttpPost("{bookingId:guid}/access-code/reveal")]
    [ProducesResponseType(typeof(AccessCodeRevealDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AccessCodeRevealDto>> RevealAccessCode(
        Guid bookingId,
        [FromServices] IFeatureFlags featureFlags,
        [FromServices] IdentityOperatorWorkbench workbench,
        CancellationToken cancellationToken)
    {
        if (!IdentityReviewEvidenceStore.IsWorkbenchOn(featureFlags))
            return NotFound();

        var userId = GetUserId();
        if (userId == null)
            return Unauthorized();

        var scope = await ResolveScopeAsync(userId);
        if (scope == null)
            return Unauthorized();

        var result = await workbench.RevealAccessCodeAsync(scope, bookingId, userId, cancellationToken);
        if (result.Code is null)
        {
            var problem = AccessCodeProblems.GetValueOrDefault(result.Status, AccessCodeProblems[AccessCodeDeliveryStatuses.Unavailable]);
            return this.ApiProblem(problem.Status, problem.Code, problem.Resource);
        }

        NeverCached();
        return Ok(new AccessCodeRevealDto { Code = result.Code });
    }

    [HttpGet("register")]
    [ProducesResponseType(typeof(IdentityRegisterPageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IdentityRegisterPageDto>> GetRegister(
        [FromQuery] Guid? bookingId,
        [FromQuery] Guid? propertyId,
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        [FromQuery] string? action,
        [FromQuery] int page,
        [FromQuery] int pageSize,
        [FromServices] IFeatureFlags featureFlags,
        [FromServices] IIdentityVerificationRegister register,
        CancellationToken cancellationToken)
    {
        if (!IdentityReviewEvidenceStore.IsWorkbenchOn(featureFlags))
            return NotFound();

        var userId = GetUserId();
        if (userId == null)
            return Unauthorized();

        var scope = await ResolveScopeAsync(userId);
        if (scope == null)
            return Unauthorized();

        var query = RegisterQuery(bookingId, propertyId, from, to, action, Math.Max(page, 1), Math.Clamp(pageSize <= 0 ? 50 : pageSize, 1, IdentityRegisterQuery.MaxPageSize));
        var result = await register.ListAsync(scope, query, cancellationToken);

        NeverCached();
        return Ok(IdentityRegisterPageDto.From(result));
    }

    [HttpGet("register/export.csv")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ExportRegister(
        [FromQuery] Guid? bookingId,
        [FromQuery] Guid? propertyId,
        [FromQuery] DateOnly? from,
        [FromQuery] DateOnly? to,
        [FromQuery] string? action,
        [FromServices] IFeatureFlags featureFlags,
        [FromServices] IIdentityVerificationRegister register,
        CancellationToken cancellationToken)
    {
        if (!IdentityReviewEvidenceStore.IsWorkbenchOn(featureFlags))
            return NotFound();

        var userId = GetUserId();
        if (userId == null)
            return Unauthorized();

        var scope = await ResolveScopeAsync(userId);
        if (scope == null)
            return Unauthorized();

        var query = RegisterQuery(bookingId, propertyId, from, to, action, 1, IdentityRegisterQuery.ExportLimit);
        var result = await register.ListAsync(scope, query, cancellationToken);
        var bytes = IdentityRegisterCsv.Write(result);

        logger.LogInformation("User {UserId} exported the identity verification register, {Rows} entries, chain intact {Intact}", userId, result.Items.Count, result.Chain.Intact);
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
        {
            FileName = IdentityRegisterCsv.FileName(timeProvider.GetUtcNow().UtcDateTime),
        }.ToString();
        return File(bytes, IdentityRegisterCsv.ContentType);
    }

    private static IdentityRegisterQuery RegisterQuery(Guid? bookingId, Guid? propertyId, DateOnly? from, DateOnly? to, string? action, int page, int pageSize) => new(
        bookingId,
        propertyId,
        from is { } first ? Core.Utilities.RomeCalendar.StartOfDayUtc(first) : null,
        to is { } last ? Core.Utilities.RomeCalendar.StartOfDayUtc(last.AddDays(1)) : null,
        IdentityRegisterActions.All.Contains(action ?? string.Empty, StringComparer.Ordinal) ? action : null,
        page,
        pageSize);

    private ObjectResult WorkbenchProblem(string error) =>
        WorkbenchProblems.TryGetValue(error, out var problem)
            ? this.ApiProblem(problem.Status, error, problem.Resource)
            : this.ApiProblem(StatusCodes.Status409Conflict, WorkbenchErrors.Unavailable, "VerificationWorkbenchUnavailable");
}
