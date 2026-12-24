using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Identity;
using Casazen.Core.Identity.Contracts;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.CheckIn.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Identity.Services;

// The operator's side of a verification that the online check-in could not close, or that never started: a person compares what the
// guest sent (or what they received elsewhere: the CasaZen chat, WhatsApp, e-mail, in person), states how they verified and the document
// data, and decides. Every decision and every piece of evidence goes to the register; an approval sends the access code.
public sealed class IdentityOperatorWorkbench(
    AppDbContext db,
    IdentityReviewEvidenceStore evidence,
    IIdentityVerificationRegister register,
    VerifiedAccessCodeDelivery codes,
    IVerificationOperatorAlerts alerts,
    IDomainEventRecorder domainEvents,
    TimeProvider clock,
    ILogger<IdentityOperatorWorkbench> logger,
    WhatsAppMediaService? whatsAppMedia = null,
    GuestChatDelivery? chats = null)
{
    public const int NoteMinLength = 3;

    public const int NoteMaxLength = 2000;

    public const int MessageMaxLength = 1000;

    public async Task<WorkbenchCase?> GetCaseAsync(HostScope scope, Guid bookingId, string operatorUserId, CancellationToken ct)
    {
        var booking = await BookingInScope(scope, bookingId).AsNoTracking().Include(b => b.Guest).Include(b => b.Property).FirstOrDefaultAsync(ct);
        if (booking is null)
            return null;

        var latest = await LatestOutcomeAsync(booking.OrgId, bookingId, ct);
        var head = await db.StayGuests.AsNoTracking()
            .Where(g => g.OrgId == booking.OrgId && g.BookingId == bookingId)
            .OrderBy(g => g.Position)
            .FirstOrDefaultAsync(ct);
        var prefill = head is null
            ? new IdentityRegisterDocument(booking.Guest.FirstName, booking.Guest.LastName, null, null, null, null, null, null, null)
            : DocumentOf(head);

        var compared = await ComparedSessionAsync(booking.OrgId, bookingId, ct);
        return new WorkbenchCase(
            booking.Id,
            booking.PropertyId,
            booking.Property.Name,
            GuestName(booking.Guest),
            booking.CheckInDate,
            booking.CheckOutDate,
            latest is { Method: VerificationMethod.Operator, Outcome: BiometricOutcome.Escalate } ? null : latest?.Outcome,
            CanDecide(booking),
            prefill,
            await evidence.ListAsync(scope, bookingId, ct) ?? [],
            compared?.Check,
            compared is { Check.MrzRead: true } ? await evidence.ReadReadingAsync(scope, bookingId, compared.SessionId, operatorUserId, ct) : null);
    }

    private sealed record ComparedSession(Guid SessionId, DocumentCheck Check);

    // The session keeps how the document compared with the check-in data; the values read are with the evidence of the review. The case shows the head of the stay, so a
    // comparison made for another guest is not shown next to their data.
    private async Task<ComparedSession?> ComparedSessionAsync(Guid orgId, Guid bookingId, CancellationToken ct)
    {
        var session = await db.GuestCheckInSessions.AsNoTracking()
            .Where(s => s.OrgId == orgId && s.BookingId == bookingId && s.DocumentCheckJson != null)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(ct);
        return session is not null && IdentityVerificationFlowService.ReadCheck(session) is { VerifyingGuestPosition: 0 } stored ? new(session.Id, stored.Check) : null;
    }

    public async Task<WorkbenchDecisionResult> DecideAsync(HostScope scope, Guid bookingId, WorkbenchDecision decision, string operatorUserId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorUserId);

        var method = decision.Method ?? IdentityVerificationMethods.OnlineReview;
        if (!IdentityVerificationMethods.Manual.Contains(method, StringComparer.Ordinal))
            return WorkbenchDecisionResult.Refused(WorkbenchErrors.MethodInvalid);

        var note = decision.Note?.Trim();
        if (note is null || note.Length < NoteMinLength || note.Length > NoteMaxLength)
            return WorkbenchDecisionResult.Refused(WorkbenchErrors.NoteRequired);

        if (decision.Approve && decision.Document?.IsIdentifying != true)
            return WorkbenchDecisionResult.Refused(WorkbenchErrors.DocumentRequired);

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.VerificationPhotoRequest, bookingId.ToString("N")));

        var booking = await BookingInScope(scope, bookingId).Include(b => b.Guest).FirstOrDefaultAsync(ct);
        if (booking is null)
            return WorkbenchDecisionResult.Refused(WorkbenchErrors.NotFound);
        if (!CanDecide(booking))
            return WorkbenchDecisionResult.Refused(WorkbenchErrors.StayNotActive);

        var latest = await LatestOutcomeAsync(booking.OrgId, bookingId, ct);
        if (decision.Approve && latest?.Outcome == BiometricOutcome.Accept)
            return WorkbenchDecisionResult.Refused(WorkbenchErrors.AlreadyApproved);

        var now = clock.GetUtcNow().UtcDateTime;
        var outcome = decision.Approve ? BiometricOutcome.Accept : BiometricOutcome.Reject;
        var sessions = await db.GuestCheckInSessions
            .Where(s => s.OrgId == booking.OrgId && s.BookingId == bookingId)
            .ToListAsync(ct);
        var latestSession = sessions.OrderByDescending(s => s.CreatedAt).FirstOrDefault();
        if (latestSession is not null)
        {
            latestSession.BiometricOutcome = outcome;
            latestSession.UpdatedAt = now;
        }

        if (!decision.Approve)
        {
            foreach (var open in sessions.Where(s => s.IsOpen))
            {
                open.Status = GuestCheckInSessionStatus.Scaduto;
                open.UpdatedAt = now;
            }
        }

        var automatic = await db.BiometricVerificationLogs.AsNoTracking()
            .Where(l => l.BookingId == bookingId && l.Method == VerificationMethod.Biometric)
            .OrderByDescending(l => l.CreatedAt)
            .Select(l => new { l.ModelName, l.ModelVersion, l.ThresholdsJson, l.ReasonsJson, l.Provisional })
            .FirstOrDefaultAsync(ct);
        db.BiometricVerificationLogs.Add(new BiometricVerificationLog
        {
            OrgId = booking.OrgId,
            BookingId = bookingId,
            GuestId = booking.GuestId,
            Outcome = outcome,
            Method = VerificationMethod.Operator,
            Attempts = latestSession?.BiometricAttempts ?? 0,
            ModelName = automatic?.ModelName ?? VerificationQueueService.OperatorModelName,
            ModelVersion = automatic?.ModelVersion ?? VerificationQueueService.OperatorModelVersion,
            ThresholdsJson = automatic?.ThresholdsJson ?? "{}",
            ReasonsJson = automatic?.ReasonsJson ?? "[]",
            Provisional = automatic?.Provisional ?? false,
            OperatorUserId = operatorUserId,
            OperatorNote = note,
            CreatedAt = now,
        });

        if (decision.Approve)
        {
            domainEvents.Record(
                DomainEventType.IdVerificationCompleted,
                bookingId,
                new IdVerificationCompletedPayload(bookingId, booking.PropertyId, IdVerificationMethods.Operator),
                orgId: booking.OrgId);
        }

        await db.SaveChangesAsync(ct);

        var seen = await LiveEvidenceAsync(booking.OrgId, bookingId, ct);
        await register.AppendAsync(new IdentityRegisterAppend(
            booking.OrgId,
            bookingId,
            booking.PropertyId,
            decision.Approve ? IdentityRegisterActions.Approved : IdentityRegisterActions.Rejected,
            method,
            operatorUserId,
            new IdentityRegisterPayload(GuestName(booking.Guest), null, note, decision.Document, seen, []),
            now), ct);

        if (transaction is not null)
            await transaction.CommitAsync(ct);

        logger.LogInformation(
            "Verification of booking {BookingId} decided by {UserId}: {Outcome} ({Method}, {Evidence} pictures)", bookingId, operatorUserId, outcome, method, seen.Count);

        await AfterDecisionAsync(booking.OrgId, bookingId);

        AccessCodeDeliveryResult? delivery = null;
        if (decision.Approve && decision.SendAccessCode)
            delivery = await codes.SendAsync(booking.OrgId, bookingId, operatorUserId, CancellationToken.None);

        return new WorkbenchDecisionResult(null, outcome, delivery);
    }

    // A rejection is not final while the stay still needs the verification: the operator takes the case back, with the reason in the register.
    public async Task<WorkbenchDecisionResult> ReopenAsync(HostScope scope, Guid bookingId, string? note, string operatorUserId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorUserId);

        var reason = note?.Trim();
        if (reason is null || reason.Length < NoteMinLength || reason.Length > NoteMaxLength)
            return WorkbenchDecisionResult.Refused(WorkbenchErrors.NoteRequired);

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.VerificationPhotoRequest, bookingId.ToString("N")));

        var booking = await BookingInScope(scope, bookingId).Include(b => b.Guest).FirstOrDefaultAsync(ct);
        if (booking is null)
            return WorkbenchDecisionResult.Refused(WorkbenchErrors.NotFound);
        if (!CanDecide(booking))
            return WorkbenchDecisionResult.Refused(WorkbenchErrors.StayNotActive);

        var latest = await LatestOutcomeAsync(booking.OrgId, bookingId, ct);
        if (latest?.Outcome == BiometricOutcome.Accept)
            return WorkbenchDecisionResult.Refused(WorkbenchErrors.AlreadyApproved);
        if (latest is not { Method: VerificationMethod.Operator, Outcome: BiometricOutcome.Reject })
            return WorkbenchDecisionResult.Refused(WorkbenchErrors.NotRejected);

        var now = clock.GetUtcNow().UtcDateTime;
        var latestSession = await db.GuestCheckInSessions
            .Where(s => s.OrgId == booking.OrgId && s.BookingId == bookingId)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(ct);
        db.BiometricVerificationLogs.Add(new BiometricVerificationLog
        {
            OrgId = booking.OrgId,
            BookingId = bookingId,
            GuestId = booking.GuestId,
            Outcome = BiometricOutcome.Escalate,
            Method = VerificationMethod.Operator,
            Attempts = latestSession?.BiometricAttempts ?? 0,
            ModelName = VerificationQueueService.OperatorModelName,
            ModelVersion = VerificationQueueService.OperatorModelVersion,
            ThresholdsJson = "{}",
            ReasonsJson = "[]",
            OperatorUserId = operatorUserId,
            OperatorNote = reason,
            CreatedAt = now,
        });
        if (latestSession is not null)
        {
            // The hand-off starts after the reopening row (which is not a decision), so the queue lists the case under «to verify» again.
            latestSession.OperatorRequestedAt = now.AddMilliseconds(1);
            latestSession.BiometricOutcome = BiometricOutcome.Escalate;
            latestSession.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        await register.AppendAsync(new IdentityRegisterAppend(
            booking.OrgId, bookingId, booking.PropertyId, IdentityRegisterActions.Reopened, null, operatorUserId,
            IdentityRegisterPayload.Empty(GuestName(booking.Guest)) with { Note = reason },
            now), ct);

        if (transaction is not null)
            await transaction.CommitAsync(ct);

        logger.LogInformation("Rejected verification of booking {BookingId} reopened by {UserId}", bookingId, operatorUserId);
        return new WorkbenchDecisionResult(null, null, null);
    }

    public async Task<WorkbenchEvidenceResult> AddEvidenceAsync(
        HostScope scope,
        Guid bookingId,
        IdentityEvidenceKind kind,
        string source,
        byte[] bytes,
        string operatorUserId,
        CancellationToken ct)
    {
        if (!evidence.WorkbenchOn)
            return WorkbenchEvidenceResult.Refused(WorkbenchErrors.Unavailable);
        if (kind is IdentityEvidenceKind.DocumentPortrait or IdentityEvidenceKind.Frame
            || !IdentityEvidenceSources.All.Contains(source, StringComparer.Ordinal) || source == IdentityEvidenceSources.CheckIn)
            return WorkbenchEvidenceResult.Refused(WorkbenchErrors.EvidenceInvalid);
        if (bytes.Length == 0 || bytes.Length > IdentityReviewEvidenceStore.MaxUploadBytes)
            return WorkbenchEvidenceResult.Refused(WorkbenchErrors.EvidenceTooLarge);

        var contentType = IdentityReviewEvidenceStore.SniffContentType(bytes);
        if (contentType is null)
            return WorkbenchEvidenceResult.Refused(WorkbenchErrors.EvidenceType);

        var booking = await BookingInScope(scope, bookingId).AsNoTracking().Include(b => b.Guest).Include(b => b.Property).FirstOrDefaultAsync(ct);
        if (booking is null)
            return WorkbenchEvidenceResult.Refused(WorkbenchErrors.NotFound);
        if (!CanDecide(booking))
            return WorkbenchEvidenceResult.Refused(WorkbenchErrors.StayNotActive);

        var sessionId = await db.GuestCheckInSessions.AsNoTracking()
            .Where(s => s.OrgId == booking.OrgId && s.BookingId == bookingId)
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => (Guid?)s.Id)
            .FirstOrDefaultAsync(ct);
        var kept = await evidence.KeepAsync(
            new KeepEvidenceInput(booking.OrgId, bookingId, sessionId, booking.GuestId, false, source, operatorUserId,
                [new EvidencePictureInput(kind, contentType, bytes)]),
            ct);
        if (kept.Count == 0)
            return WorkbenchEvidenceResult.Refused(WorkbenchErrors.Unavailable);

        var item = kept[0];
        await register.AppendAsync(new IdentityRegisterAppend(
            booking.OrgId, bookingId, booking.PropertyId, IdentityRegisterActions.EvidenceAdded, null, operatorUserId,
            IdentityRegisterPayload.Empty(GuestName(booking.Guest)) with { Evidence = [EvidenceOf(item)] },
            clock.GetUtcNow().UtcDateTime), ct);
        return new WorkbenchEvidenceResult(null, item);
    }

    public async Task<WorkbenchEvidenceResult> AddWhatsAppEvidenceAsync(
        HostScope scope,
        Guid bookingId,
        Guid threadId,
        Guid messageId,
        IdentityEvidenceKind kind,
        string operatorUserId,
        CancellationToken ct)
    {
        if (whatsAppMedia is null)
            return WorkbenchEvidenceResult.Refused(WorkbenchErrors.Unavailable);

        byte[] bytes;
        try
        {
            var file = await whatsAppMedia.OpenAsync(scope, threadId, messageId, ct);
            await using (file.Content)
                bytes = await ImageBytes.ReadAllAsync(file.Content, IdentityReviewEvidenceStore.MaxUploadBytes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation("WhatsApp attachment {MessageId} not taken as evidence ({ErrorType})", messageId, ex.GetType().Name);
            return WorkbenchEvidenceResult.Refused(WorkbenchErrors.WhatsAppUnavailable);
        }

        try
        {
            return await AddEvidenceAsync(scope, bookingId, kind, IdentityEvidenceSources.WhatsApp, bytes, operatorUserId, ct);
        }
        finally
        {
            ImageBytes.Zero(bytes);
        }
    }

    public const int MaxWhatsAppAttachments = 20;

    // The pictures a guest sent on the WhatsApp conversations linked to the booking: the ones an operator may take as evidence.
    public async Task<IReadOnlyList<WhatsAppEvidenceCandidate>?> WhatsAppAttachmentsAsync(HostScope scope, Guid bookingId, CancellationToken ct)
    {
        if (!await BookingInScope(scope, bookingId).AnyAsync(ct))
            return null;

        var threads = WhatsAppChatService.InHostScope(db, scope)
            .Where(t => db.WhatsAppThreadLinks.Any(l => l.OrgId == scope.OrgId && l.ThreadId == t.Id && l.BookingId == bookingId))
            .Select(t => t.Id);
        return await db.WhatsAppMessages.AsNoTracking()
            .Where(m => m.OrgId == scope.OrgId && threads.Contains(m.ThreadId) && m.Direction == OtaMessageDirection.Inbound
                        && m.MediaId != null && (m.MediaKind == "image" || m.MediaKind == "document"))
            .OrderByDescending(m => m.SentAt)
            .Take(MaxWhatsAppAttachments)
            .Select(m => new WhatsAppEvidenceCandidate(m.ThreadId, m.Id, m.SentAt, m.MediaKind!, m.MediaMimeType))
            .ToListAsync(ct);
    }

    // The operator writes to the guest where the guest already talks to the host: the chat of the booking and its WhatsApp conversations. The text
    // stays in those conversations; the register keeps that the operator wrote and on which channels, not the text.
    public async Task<WorkbenchMessageResult> MessageGuestAsync(HostScope scope, Guid bookingId, string? text, string operatorUserId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorUserId);

        var body = text?.Trim();
        if (string.IsNullOrEmpty(body) || body.Length > MessageMaxLength)
            return WorkbenchMessageResult.Refused(WorkbenchErrors.MessageInvalid);
        if (chats is null)
            return WorkbenchMessageResult.Refused(WorkbenchErrors.Unavailable);

        var booking = await BookingInScope(scope, bookingId).AsNoTracking().Include(b => b.Guest).FirstOrDefaultAsync(ct);
        if (booking is null)
            return WorkbenchMessageResult.Refused(WorkbenchErrors.NotFound);
        if (!CanDecide(booking))
            return WorkbenchMessageResult.Refused(WorkbenchErrors.StayNotActive);

        var channels = await chats.SendAsync(booking.OrgId, bookingId, body, $"verification-message/{Guid.NewGuid():N}", CancellationToken.None, operatorUserId);
        if (channels.Count > 0)
        {
            await register.AppendAsync(new IdentityRegisterAppend(
                booking.OrgId, bookingId, booking.PropertyId, IdentityRegisterActions.GuestMessaged, null, operatorUserId,
                IdentityRegisterPayload.Empty(GuestName(booking.Guest)) with { Channels = channels },
                clock.GetUtcNow().UtcDateTime), CancellationToken.None);
        }

        logger.LogInformation("Operator {UserId} wrote to the guest of booking {BookingId} about the verification, sent on [{Channels}]", operatorUserId, bookingId, string.Join(',', channels));
        return new WorkbenchMessageResult(null, channels);
    }

    public async Task<AccessCodeDeliveryResult> SendAccessCodeAsync(HostScope scope, Guid bookingId, string operatorUserId, CancellationToken ct)
    {
        if (!await BookingInScope(scope, bookingId).AnyAsync(ct))
            return AccessCodeDeliveryResult.Failed(AccessCodeDeliveryStatuses.NotFound);

        return await codes.SendAsync(scope.OrgId, bookingId, operatorUserId, ct);
    }

    public async Task<AccessCodeReveal> RevealAccessCodeAsync(HostScope scope, Guid bookingId, string operatorUserId, CancellationToken ct)
    {
        if (!await BookingInScope(scope, bookingId).AnyAsync(ct))
            return new AccessCodeReveal(AccessCodeDeliveryStatuses.NotFound, null);

        return await codes.RevealAsync(scope.OrgId, bookingId, operatorUserId, ct);
    }

    public Task RecordAsync(Guid orgId, Guid bookingId, Guid propertyId, string action, string? operatorUserId, IdentityRegisterPayload payload, CancellationToken ct) =>
        register.AppendAsync(new IdentityRegisterAppend(orgId, bookingId, propertyId, action, null, operatorUserId, payload, clock.GetUtcNow().UtcDateTime), ct);

    public async Task<IReadOnlyList<IdentityRegisterEvidence>> LiveEvidenceAsync(Guid orgId, Guid bookingId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var rows = await db.IdentityReviewEvidences.AsNoTracking()
            .Where(e => e.OrgId == orgId && e.BookingId == bookingId && e.DeletedAt == null && e.ExpiresAt > now
                        && e.Kind != IdentityEvidenceKind.DocumentReading)
            .OrderBy(e => e.CreatedAt)
            .Select(e => new IdentityEvidenceItem(e.Id, e.Kind, e.CreatedAt, e.ExpiresAt, e.Source, e.ContentSha256, e.ContentType))
            .ToListAsync(ct);
        return rows.Select(EvidenceOf).ToList();
    }

    private static IdentityRegisterEvidence EvidenceOf(IdentityEvidenceItem item) =>
        new(IdentityEvidenceKinds.Code(item.Kind), item.Source ?? IdentityEvidenceSources.CheckIn, item.ContentSha256 ?? string.Empty, item.CreatedAt);

    private async Task AfterDecisionAsync(Guid orgId, Guid bookingId)
    {
        try
        {
            await evidence.DeleteForBookingAsync(orgId, bookingId, IdentityEvidenceDeletionReasons.Decided, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Verification of booking {BookingId} decided: its evidence was not deleted ({ErrorType}); the hourly purge deletes it", bookingId, ex.GetType().Name);
        }

        try
        {
            await alerts.ResolveAsync(orgId, bookingId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Verification of booking {BookingId} decided: its To do was not closed ({ErrorType})", bookingId, ex.GetType().Name);
        }
    }

    private IQueryable<Booking> BookingInScope(HostScope scope, Guid bookingId) =>
        db.Bookings.Where(b => b.Id == bookingId && b.OrgId == scope.OrgId).InScope(scope);

    private static bool CanDecide(Booking booking) =>
        booking.Status is BookingStatus.Confirmed or BookingStatus.CheckedIn
        && booking.NoShowAt is null
        && booking.Guest.DataAnonymizedDate is null;

    private async Task<LatestOutcome?> LatestOutcomeAsync(Guid orgId, Guid bookingId, CancellationToken ct) =>
        await db.BiometricVerificationLogs.AsNoTracking()
            .Where(l => l.OrgId == orgId && l.BookingId == bookingId)
            .OrderByDescending(l => l.CreatedAt)
            .Select(l => new LatestOutcome(l.Outcome, l.Method))
            .FirstOrDefaultAsync(ct);

    private static IdentityRegisterDocument DocumentOf(StayGuest guest) => new(
        guest.FirstName,
        guest.LastName,
        guest.DateOfBirth is { } birth ? DateOnly.FromDateTime(birth) : null,
        string.IsNullOrWhiteSpace(guest.CitizenshipName) ? guest.CitizenshipCode : guest.CitizenshipName,
        guest.DocumentType?.ToString() ?? guest.DocumentTypeCode,
        string.IsNullOrWhiteSpace(guest.DocumentNumber) ? null : guest.DocumentNumber,
        null,
        string.IsNullOrWhiteSpace(guest.DocumentIssuePlaceName) ? guest.DocumentIssuePlaceCode : guest.DocumentIssuePlaceName,
        guest.DocumentExpiresOn);

    private static string GuestName(Guest guest) => $"{guest.FirstName} {guest.LastName}".Trim();

    private sealed record LatestOutcome(BiometricOutcome Outcome, VerificationMethod Method);
}

public static class WorkbenchErrors
{
    public const string NotFound = "verification_booking_not_found";
    public const string StayNotActive = "verification_stay_not_active";
    public const string MethodInvalid = "verification_method_invalid";
    public const string NoteRequired = "verification_note_required";
    public const string DocumentRequired = "verification_document_required";
    public const string AlreadyApproved = "verification_already_approved";
    public const string NotRejected = "verification_not_rejected";
    public const string Unavailable = "verification_workbench_unavailable";
    public const string EvidenceInvalid = "verification_evidence_invalid";
    public const string EvidenceTooLarge = "verification_evidence_too_large";
    public const string EvidenceType = "verification_evidence_type";
    public const string WhatsAppUnavailable = "verification_whatsapp_unavailable";
    public const string MessageInvalid = "verification_message_invalid";
}

public sealed record WorkbenchDecision(bool Approve, string? Method, string? Note, IdentityRegisterDocument? Document, bool SendAccessCode = true);

public sealed record WorkbenchMessageResult(string? Error, IReadOnlyList<string> Channels)
{
    public static WorkbenchMessageResult Refused(string error) => new(error, []);
}

public sealed record WorkbenchDecisionResult(string? Error, BiometricOutcome? Outcome, AccessCodeDeliveryResult? AccessCode)
{
    public static WorkbenchDecisionResult Refused(string error) => new(error, null, null);
}

public sealed record WorkbenchEvidenceResult(string? Error, IdentityEvidenceItem? Item)
{
    public static WorkbenchEvidenceResult Refused(string error) => new(error, null);
}

public sealed record WhatsAppEvidenceCandidate(Guid ThreadId, Guid MessageId, DateTime ReceivedAt, string MediaKind, string? ContentType);

public sealed record WorkbenchCase(
    Guid BookingId,
    Guid PropertyId,
    string PropertyName,
    string GuestName,
    DateTime CheckInDate,
    DateTime CheckOutDate,
    BiometricOutcome? Outcome,
    bool CanDecide,
    IdentityRegisterDocument Prefill,
    IReadOnlyList<IdentityEvidenceItem> Evidence,
    DocumentCheck? DocumentCheck = null,
    DocumentReadingEvidence? Reading = null);
