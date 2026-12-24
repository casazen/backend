using System.Globalization;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Exceptions;
using Casazen.Core.Identity;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Core.Identity.Contracts;
using Casazen.Infrastructure.CheckIn.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// Operator queue for manual biometric verification (NF-12, ADR-013). Allows hosts to review and decide on
/// bookings where biometric verification escalated, failed multiple times, or was declined by the guest.
/// </summary>
/// <remarks>
/// E03/F04/US02/T03: the queue also lists the sessions the guest sent to an operator and the refused consents, each with the technical reasons
/// of its last automatic outcome; every decision writes a <see cref="BiometricVerificationLog"/> row (<see cref="VerificationMethod.Operator"/>),
/// closes the "To do" of the booking. Every
/// read and write goes through the caller's scope (<see cref="SessionsInScope"/>): a booking of a property the caller does not reach is not
/// listed, not decided, not counted.
/// </remarks>
public class VerificationQueueService(
    AppDbContext db,
    IEmailQueue emailQueue,
    PublicSiteLinks links,
    IGuestCheckInService guestCheckInService,
    ILogger<VerificationQueueService> logger,
    TimeProvider? timeProvider = null,
    IAccessCodeService? accessCodes = null,
    IInternalActivityService? activities = null,
    IDomainEventRecorder? domainEvents = null,
    AgencyDomainLinks? agencyLinks = null,
    IGuestEmailBrandingProvider? emailBranding = null,
    IdentityReviewEvidenceStore? reviewEvidence = null,
    GuestChatDelivery? chats = null,
    IIdentityVerificationRegister? register = null) : IVerificationQueueService
{
    internal const string OperatorModelName = "operator";

    internal const string OperatorModelVersion = "n/a";

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    private bool WorkbenchOn => reviewEvidence?.WorkbenchOn == true;

    public async Task<IReadOnlyList<PendingVerification>> GetPendingVerificationsAsync(
        string userId,
        HostScope scope,
        CancellationToken cancellationToken = default)
    {
        var query = from session in PendingSessions(scope)
                    join booking in db.Bookings on session.BookingId equals booking.Id
                    join property in db.Properties on booking.PropertyId equals property.Id
                    join guest in db.Guests on booking.GuestId equals guest.Id
                    select new
                    {
                        booking.Id,
                        PropertyId = property.Id,
                        property.Name,
                        booking.CheckInDate,
                        booking.CheckOutDate,
                        guest.FirstName,
                        guest.LastName,
                        guest.Email,
                        session.BiometricOutcome,
                        session.BiometricAttempts,
                        session.UpdatedAt,
                        SessionCreatedAt = session.CreatedAt,
                    };

        var found = await query
            .OrderBy(v => v.CheckInDate)
            .ToListAsync(cancellationToken);

        var results = found
            .GroupBy(v => v.Id)
            .Select(g => g.OrderByDescending(v => v.SessionCreatedAt).First())
            .OrderBy(v => v.CheckInDate)
            .ToList();

        var bookingIds = results.Select(r => r.Id).Distinct().ToList();
        var automatic = (await db.BiometricVerificationLogs
                .AsNoTracking()
                .Where(l => bookingIds.Contains(l.BookingId) && l.Method == VerificationMethod.Biometric)
                .Select(l => new { l.BookingId, l.CreatedAt, l.ReasonsJson, l.Provisional, l.DecisionMode, l.ShadowOutcome, l.PolicyVersion, l.FormatId, l.Channel })
                .ToListAsync(cancellationToken))
            .GroupBy(l => l.BookingId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.CreatedAt).First());

        var awaiting = WorkbenchOn ? await AwaitingGuestAsync(scope, bookingIds, cancellationToken) : [];
        bookingIds.AddRange(awaiting.Select(a => a.BookingId));
        foreach (var item in awaiting.Where(a => !automatic.ContainsKey(a.BookingId)))
        {
            var last = await db.BiometricVerificationLogs
                .AsNoTracking()
                .Where(l => l.BookingId == item.BookingId && l.Method == VerificationMethod.Biometric)
                .OrderByDescending(l => l.CreatedAt)
                .Select(l => new { l.BookingId, l.CreatedAt, l.ReasonsJson, l.Provisional, l.DecisionMode, l.ShadowOutcome, l.PolicyVersion, l.FormatId, l.Channel })
                .FirstOrDefaultAsync(cancellationToken);
            if (last is not null)
                automatic[item.BookingId] = last;
        }

        var evidence = reviewEvidence is null
            ? new Dictionary<Guid, PendingEvidenceSummary>()
            : await reviewEvidence.SummariesAsync(scope.OrgId, bookingIds, cancellationToken);

        return results.Select(r =>
        {
            var last = automatic.GetValueOrDefault(r.Id);
            return new PendingVerification(
                r.Id,
                r.PropertyId,
                r.Name,
                r.CheckInDate,
                r.CheckOutDate,
                $"{r.FirstName} {r.LastName}".Trim(),
                r.Email,
                r.BiometricOutcome,
                r.BiometricAttempts,
                r.UpdatedAt,
                VerificationReasons.Parse(last?.ReasonsJson),
                last?.Provisional ?? false,
                last?.DecisionMode ?? IdentityDecisionMode.Legacy,
                last?.ShadowOutcome,
                last?.PolicyVersion,
                last?.FormatId,
                last?.Channel,
                evidence.GetValueOrDefault(r.Id));
        }).Concat(awaiting.Select(a =>
        {
            var last = automatic.GetValueOrDefault(a.BookingId);
            return new PendingVerification(
                a.BookingId,
                a.PropertyId,
                a.PropertyName,
                a.CheckInDate,
                a.CheckOutDate,
                a.GuestName,
                a.GuestEmail,
                a.Outcome,
                a.Attempts,
                a.RequestedAt,
                VerificationReasons.Parse(last?.ReasonsJson),
                last?.Provisional ?? false,
                last?.DecisionMode ?? IdentityDecisionMode.Legacy,
                last?.ShadowOutcome,
                last?.PolicyVersion,
                last?.FormatId,
                last?.Channel,
                evidence.GetValueOrDefault(a.BookingId),
                VerificationStages.AwaitingGuest,
                a.RequestedAt);
        })).ToList();
    }

    // The verifications a person sent back to the guest for a new photo: they stay on the operator's list, workable, until someone decides
    // or the new attempt passes on its own.
    private async Task<List<AwaitingGuestRow>> AwaitingGuestAsync(HostScope scope, IReadOnlyCollection<Guid> listed, CancellationToken ct)
    {
        var awaitingIds = VerificationHandOff.AwaitingReplacementPhoto(db, scope.OrgId);
        var rows = await db.Bookings.InScope(scope)
            .Where(b => b.OrgId == scope.OrgId
                        && (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn)
                        && b.NoShowAt == null
                        && awaitingIds.Contains(b.Id))
            .Select(b => new
            {
                b.Id,
                b.PropertyId,
                PropertyName = b.Property.Name,
                b.CheckInDate,
                b.CheckOutDate,
                b.Guest.FirstName,
                b.Guest.LastName,
                b.Guest.Email,
                RequestedAt = db.BiometricVerificationLogs
                    .Where(l => l.BookingId == b.Id && l.Method == VerificationMethod.Operator && l.Outcome == BiometricOutcome.Escalate)
                    .Max(l => (DateTime?)l.CreatedAt),
                Session = db.GuestCheckInSessions
                    .Where(s => s.BookingId == b.Id)
                    .OrderByDescending(s => s.CreatedAt)
                    .Select(s => new { s.BiometricOutcome, s.BiometricAttempts })
                    .FirstOrDefault(),
            })
            .ToListAsync(ct);

        return rows
            .Where(r => !listed.Contains(r.Id))
            .OrderBy(r => r.CheckInDate)
            .Select(r => new AwaitingGuestRow(
                r.Id,
                r.PropertyId,
                r.PropertyName,
                r.CheckInDate,
                r.CheckOutDate,
                $"{r.FirstName} {r.LastName}".Trim(),
                r.Email,
                r.Session?.BiometricOutcome,
                r.Session?.BiometricAttempts ?? 0,
                r.RequestedAt ?? UtcNow()))
            .ToList();
    }

    private sealed record AwaitingGuestRow(
        Guid BookingId,
        Guid PropertyId,
        string PropertyName,
        DateTime CheckInDate,
        DateTime CheckOutDate,
        string GuestName,
        string? GuestEmail,
        BiometricOutcome? Outcome,
        int Attempts,
        DateTime RequestedAt);

    public async Task<bool> RequestNewPhotoAsync(
        Guid bookingId,
        HostScope scope,
        string? operatorUserId = null,
        CancellationToken cancellationToken = default) =>
        (await RequestNewPhotoWithLinkAsync(bookingId, scope, operatorUserId, cancellationToken)).Done;

    // With the workbench a guest with no e-mail is still reachable: the link goes on every conversation of the booking (chat, WhatsApp) and back to
    // the operator, who can pass it on by phone or any other way; the pictures already sent stay for the operator until the decision.
    public async Task<NewPhotoRequestOutcome> RequestNewPhotoWithLinkAsync(
        Guid bookingId,
        HostScope scope,
        string? operatorUserId = null,
        CancellationToken cancellationToken = default)
    {
        var workbench = WorkbenchOn;
        var session = await SessionsInScope(scope)
            .Include(s => s.Booking)
                .ThenInclude(b => b.Guest)
            .Include(s => s.Booking)
                .ThenInclude(b => b.Property)
            .Where(s => s.BookingId == bookingId)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (session == null)
        {
            logger.LogWarning("No check-in session found in the caller scope for booking {BookingId}", bookingId);
            return NewPhotoRequestOutcome.Failed;
        }

        var booking = session.Booking;
        var guest = booking.Guest;
        var hasEmail = !string.IsNullOrWhiteSpace(guest.Email);
        if (!hasEmail && !workbench)
        {
            logger.LogWarning("Guest {GuestId} of booking {BookingId} has no email address", guest.Id, bookingId);
            return NewPhotoRequestOutcome.Failed;
        }

        if (!links.IsConfigured)
        {
            logger.LogWarning(
                "Cannot send new photo request email for booking {BookingId}: public site URL not configured",
                bookingId);
            return NewPhotoRequestOutcome.Failed;
        }

        await using var requestLock = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(
            db, PostgresAdvisoryLocks.Scope.VerificationPhotoRequest, bookingId.ToString("N"), cancellationToken);
        if (requestLock is null)
            throw new DomainConflictException("verification_photo_request_in_progress", "ConflictDetail");

        var now = UtcNow();
        var recentEnough = workbench ? now.AddMinutes(-1) : DateTime.MinValue;
        if (await VerificationHandOff.AwaitingReplacementPhoto(db, scope.OrgId).ContainsAsync(bookingId, cancellationToken)
            && await db.GuestCheckInSessions.AnyAsync(s => s.BookingId == bookingId && s.ExpiresAt > now && s.CreatedAt >= recentEnough
                && (s.Status == GuestCheckInSessionStatus.Inviato || s.Status == GuestCheckInSessionStatus.InCompilazione), cancellationToken))
            return new NewPhotoRequestOutcome(true, null, []);

        var pending = await PendingSessions(scope).Where(s => s.BookingId == bookingId)
            .OrderByDescending(s => s.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        var withOperator = pending is not null || await VerificationHandOff.IsWithOperatorAsync(db, bookingId, cancellationToken);

        if (pending is { OperatorRequestedAt: null })
        {
            pending.OperatorRequestedAt = pending.CreatedAt;
            await db.SaveChangesAsync(cancellationToken);
        }

        // Hangfire is independent of EF. Commit the usable link before publishing it, and keep the hand-off until queueing succeeds.
        // E40/F01/US01/T03: the link is on the agency's own domain when its guest area is served there, on the CasaZen domain otherwise; read
        // before the link is issued, so nothing waits between the new link and its e-mail.
        var agencyCheckInLinks = await agencyLinks.ForOrgOrPlatformAsync(links, booking.OrgId, cancellationToken);
        var newLink = await guestCheckInService.IssueLinkAsync(bookingId, booking.OrgId);
        var checkInLink = agencyCheckInLinks.GuestCheckIn(newLink.Token);
        var guestName = $"{guest.FirstName} {guest.LastName}".Trim();
        var propertyName = booking.Property.Name;
        var culture = workbench ? GuestLanguages.CultureOf(GuestLanguages.Resolve(session.Language, null)) : EmailTemplates.DefaultCulture;
        var channels = new List<string>();

        if (hasEmail)
        {
            var branding = await emailBranding.ForOrgOrNullAsync(booking.OrgId, cancellationToken);
            var email = EmailTemplates.GuestNewPhotoRequest(
                culture,
                guestName,
                propertyName,
                booking.CheckInDate,
                checkInLink,
                branding);

            if (emailQueue.Enqueue(guest.Email, email, EmailTemplates.Names.GuestNewPhotoRequest))
            {
                channels.Add(GuestChatDelivery.Email);
            }
            else if (!workbench)
            {
                logger.LogWarning(
                    "New photo request email for booking {BookingId} not queued",
                    bookingId);
                return NewPhotoRequestOutcome.Failed;
            }
        }

        if (workbench && chats is not null)
        {
            var text = string.Format(culture, EmailTexts.Get("GuestNewPhotoRequest_Chat", culture), propertyName, checkInLink);
            channels.AddRange(await chats.SendAsync(booking.OrgId, bookingId, text, $"new-photo/{newLink.SessionId:N}", CancellationToken.None));
        }

        // The email now contains the new link. Finish persisting it even if the HTTP client disconnects.
        if (withOperator)
        {
            await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(CancellationToken.None) : null;
            await AddReopenAsync(pending ?? session, operatorUserId, CancellationToken.None);
            await CloseTodoAsync(session.OrgId, bookingId, operatorUserId, CancellationToken.None);
            if (transaction is not null)
                await transaction.CommitAsync(CancellationToken.None);
        }

        // Asking for a new photo is the reviewer's answer to these pictures: they go now, as with an approval or a rejection, and the next attempt brings its own.
        // With the workbench the verification is still the operator's: the pictures stay beside the new ones until the decision.
        if (!workbench)
            await DeleteEvidenceOfTheDecisionAsync(session.OrgId, bookingId);

        if (workbench && register is not null)
        {
            await register.AppendAsync(new IdentityRegisterAppend(
                booking.OrgId, bookingId, booking.PropertyId, IdentityRegisterActions.NewPhotoRequested, null, operatorUserId,
                IdentityRegisterPayload.Empty(guestName) with { Channels = channels },
                UtcNow()), CancellationToken.None);
        }

        logger.LogInformation(
            "Requested new photo for booking {BookingId}, new session {SessionId} issued, sent on [{Channels}]",
            bookingId, newLink.SessionId, string.Join(',', channels));

        return new NewPhotoRequestOutcome(true, workbench ? checkInLink : null, channels);
    }

    /// <summary>
    /// The operator proposes a video call (E22/F01/US01/T03): the link of the meeting goes to the guest by e-mail, in the guest's language, and CasaZen keeps it
    /// in no table and no log (it stays in the body of the queued e-mail, the Hangfire job, until that job expires; the service has no HTTP client: the link is
    /// not fetched either). The booking must be one the caller reaches whose verification waits for an operator; the
    /// verification is not decided by this, the operator decides after the call as ever. What is recorded is only that a call was proposed, and when, on the
    /// open "To do" of the verification (its reason and a line of its notes, in the org's language, the id of the operator not in it), and in the log of the
    /// application with the booking and the operator, no link.
    /// </summary>
    public async Task<VideoCallOutcome> ProposeVideoCallAsync(
        Guid bookingId,
        HostScope scope,
        string meetingUrl,
        string? operatorUserId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var link = VideoCallLinks.TryParse(meetingUrl);
        if (link is null)
            throw new DomainRuleException(VideoCallLinks.UrlInvalidCode, "VerificationVideoCallUrlInvalid", VideoCallLinks.MaxLength);

        var session = await PendingSessions(scope)
            .Include(s => s.Booking)
                .ThenInclude(b => b.Guest)
            .Include(s => s.Booking)
                .ThenInclude(b => b.Property)
            .Where(s => s.BookingId == bookingId)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (session == null)
        {
            logger.LogWarning("No pending verification found for booking {BookingId}: no video call proposed", bookingId);
            return VideoCallOutcome.NotPending;
        }

        var booking = session.Booking;
        var guest = booking.Guest;
        if (string.IsNullOrWhiteSpace(guest.Email))
        {
            await UpdateTodoAsync(session.OrgId, bookingId, "TodoReason_IdentityVerificationUseChat", null, null, cancellationToken);
            logger.LogInformation("Video call for booking {BookingId} not sent: the guest has no e-mail address, the portal chat is suggested", bookingId);
            return VideoCallOutcome.GuestUnreachable;
        }

        var culture = GuestLanguages.CultureOf(GuestLanguages.Resolve(session.Language, null));
        var branding = await emailBranding.ForOrgOrNullAsync(booking.OrgId, cancellationToken);
        var email = EmailTemplates.GuestVideoCall(
            culture,
            $"{guest.FirstName} {guest.LastName}".Trim(),
            booking.Property.Name,
            booking.CheckInDate,
            link.AbsoluteUri,
            branding);
        if (!emailQueue.Enqueue(guest.Email, email, EmailTemplates.Names.GuestVideoCall))
        {
            logger.LogWarning("Video call e-mail of booking {BookingId} not queued", bookingId);
            return VideoCallOutcome.NotSent;
        }

        var proposedAt = UtcNow().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        await UpdateTodoAsync(
            session.OrgId,
            bookingId,
            "TodoReason_IdentityVerificationVideoCall",
            "TodoNote_IdentityVerificationVideoCall",
            proposedAt,
            cancellationToken);
        logger.LogInformation("User {UserId} proposed a video call for booking {BookingId}", operatorUserId ?? "none", bookingId);
        await RecordDecisionAsync(session, IdentityRegisterActions.VideoCallProposed, operatorUserId, null, UtcNow(), null, [GuestChatDelivery.Email]);
        return VideoCallOutcome.Sent;
    }

    private async Task UpdateTodoAsync(
        Guid orgId,
        Guid bookingId,
        string reasonKey,
        string? noteKey,
        string? noteValue,
        CancellationToken cancellationToken)
    {
        var type = nameof(ActivityType.IdentityVerification);
        var todo = await db.InternalActivities
            .Where(a => a.OrgId == orgId
                        && a.ActivityType == type
                        && a.EntityType == InternalActivity.BookingEntityType
                        && a.EntityId == bookingId
                        && a.CompletedAt == null)
            .OrderBy(a => a.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (todo is null)
            return;

        var language = await db.Orgs
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(o => o.Id == orgId)
            .Select(o => o.DefaultLanguage)
            .FirstOrDefaultAsync(cancellationToken);
        var culture = OrgInvitationEmails.CultureOf(language);
        todo.Reason = EmailTexts.Get(reasonKey, culture);
        if (noteKey is not null)
        {
            var note = string.Format(culture, EmailTexts.Get(noteKey, culture), noteValue);
            var notes = string.IsNullOrEmpty(todo.Notes) ? note : todo.Notes + "\n" + note;
            todo.Notes = notes.Length > 2000 ? notes[^2000..] : notes;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Record manual verification outcome by the operator (AC-NF12-6).
    /// Updates the session with the operator's decision, logs it (E03/F04/US02/T03, AC-NF50-5) and, on an approval only, releases the lock
    /// code to the guest and e-mails it (AC-NF50-4).
    /// </summary>
    public async Task<bool> RecordManualVerificationAsync(
        Guid bookingId,
        HostScope scope,
        bool outcome,
        string? note,
        string? operatorUserId = null,
        CancellationToken cancellationToken = default)
    {
        var session = await PendingSessions(scope)
            .Include(s => s.Booking)
                .ThenInclude(b => b.Property)
            .Include(s => s.Booking)
                .ThenInclude(b => b.Guest)
            .Where(s => s.BookingId == bookingId)
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (session == null)
        {
            logger.LogWarning("No pending verification found for booking {BookingId}", bookingId);
            return false;
        }

        if (!outcome && string.IsNullOrWhiteSpace(note))
        {
            throw new ArgumentException("Rejection note is required when outcome is false", nameof(note));
        }

        var decided = outcome ? BiometricOutcome.Accept : BiometricOutcome.Reject;
        var now = UtcNow();
        session.BiometricOutcome = decided;
        session.UpdatedAt = now;
        await AddOperatorLogAsync(session, decided, operatorUserId, note, now, cancellationToken);

        if (outcome)
        {
            domainEvents?.Record(
                DomainEventType.IdVerificationCompleted,
                bookingId,
                new IdVerificationCompletedPayload(bookingId, session.Booking.PropertyId, IdVerificationMethods.Operator),
                orgId: session.OrgId);
        }

        await db.SaveChangesAsync(cancellationToken);
        await RecordDecisionAsync(session, outcome ? IdentityRegisterActions.Approved : IdentityRegisterActions.Rejected, operatorUserId, note, now);
        await DeleteEvidenceOfTheDecisionAsync(session.OrgId, bookingId);
        await CloseTodoAsync(session.OrgId, bookingId, operatorUserId, cancellationToken);

        logger.LogInformation(
            "Manual verification recorded for booking {BookingId}: outcome={Outcome}",
            bookingId, outcome ? "Accept" : "Reject");

        return true;
    }

    public async Task<bool> RejectVerificationAsync(
        Guid bookingId,
        HostScope scope,
        string reason,
        string? operatorUserId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Rejection reason is required", nameof(reason));
        }

        var session = await PendingSessions(scope)
            .Where(s => s.BookingId == bookingId)
            .OrderByDescending(s => s.CreatedAt)
            .Include(s => s.Booking)
            .FirstOrDefaultAsync(cancellationToken);

        if (session == null)
        {
            logger.LogWarning("No pending verification found for booking {BookingId}", bookingId);
            return false;
        }

        var now = UtcNow();
        session.BiometricOutcome = BiometricOutcome.Reject;
        session.UpdatedAt = now;
        session.Status = GuestCheckInSessionStatus.Scaduto;
        await AddOperatorLogAsync(session, BiometricOutcome.Reject, operatorUserId, reason, now, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        await RecordDecisionAsync(session, IdentityRegisterActions.Rejected, operatorUserId, reason, now);
        await DeleteEvidenceOfTheDecisionAsync(session.OrgId, bookingId);
        await CloseTodoAsync(session.OrgId, bookingId, operatorUserId, cancellationToken);

        logger.LogInformation("Verification rejected for booking {BookingId}", bookingId);

        return true;
    }

    public async Task<VerificationMetrics> GetMetricsAsync(
        HostScope scope,
        DateTime fromUtc,
        DateTime toUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var bookings = db.Bookings.InScope(scope);
        var counts = await db.BiometricVerificationLogs
            .AsNoTracking()
            .Where(l => l.OrgId == scope.OrgId
                        && l.CreatedAt >= fromUtc
                        && l.CreatedAt < toUtc
                        && bookings.Any(b => b.Id == l.BookingId))
            .GroupBy(l => new { l.Method, l.Outcome })
            .Select(g => new { g.Key.Method, g.Key.Outcome, Count = g.Count() })
            .ToListAsync(cancellationToken);

        int Count(VerificationMethod method, BiometricOutcome outcome) =>
            counts.Where(c => c.Method == method && c.Outcome == outcome).Sum(c => c.Count);

        var ok = Count(VerificationMethod.Biometric, BiometricOutcome.Accept);
        var review = Count(VerificationMethod.Biometric, BiometricOutcome.Escalate);
        var notOk = Count(VerificationMethod.Biometric, BiometricOutcome.Reject);
        var approved = Count(VerificationMethod.Operator, BiometricOutcome.Accept);
        var rejected = Count(VerificationMethod.Operator, BiometricOutcome.Reject);
        var concluded = ok + approved + rejected;
        var share = concluded == 0 ? 0 : Math.Round((double)(approved + rejected) / concluded, 4);

        return new VerificationMetrics(fromUtc, toUtc, ok, review, notOk, approved, rejected, share);
    }

    private IQueryable<GuestCheckInSession> SessionsInScope(HostScope scope)
    {
        var bookings = db.Bookings.InScope(scope);
        return db.GuestCheckInSessions.Where(s => s.OrgId == scope.OrgId && bookings.Any(b => b.Id == s.BookingId));
    }

    /// <summary>
    /// The sessions of the scope that wait for an operator: of an active stay (the one definition of <see cref="AlloggiatiStatusRules"/>: a
    /// request, a hold, a cancelled stay or a no-show is never decided), not accepted, sent to the operator (a request of the guest or the flow, a
    /// refused consent, a review: <b>whether or not a new link has replaced the session since</b>, the hand-off is the booking's, see
    /// <see cref="VerificationHandOff"/>) and with no row of an operator since the hand-off (a decision, or a new photo asked by the operator). The
    /// sessions of before E03/F04/US02 (no consent, no request recorded) keep their rule: a usable session that escalated or used three attempts.
    /// </summary>
    private IQueryable<GuestCheckInSession> PendingSessions(HostScope scope) =>
        VerificationHandOff.PendingInScope(db, scope);

    private async Task AddReopenAsync(GuestCheckInSession session, string? operatorUserId, CancellationToken cancellationToken)
    {
        db.BiometricVerificationLogs.Add(new BiometricVerificationLog
        {
            OrgId = session.OrgId,
            BookingId = session.BookingId,
            GuestId = session.Booking.GuestId,
            Outcome = BiometricOutcome.Escalate,
            Method = VerificationMethod.Operator,
            Attempts = session.BiometricAttempts,
            ModelName = OperatorModelName,
            ModelVersion = OperatorModelVersion,
            ThresholdsJson = "{}",
            ReasonsJson = "[]",
            Provisional = false,
            OperatorUserId = string.IsNullOrWhiteSpace(operatorUserId) ? null : operatorUserId,
            CreatedAt = UtcNow(),
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task AddOperatorLogAsync(
        GuestCheckInSession session,
        BiometricOutcome decided,
        string? operatorUserId,
        string? note,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var automatic = await db.BiometricVerificationLogs
            .AsNoTracking()
            .Where(l => l.BookingId == session.BookingId && l.Method == VerificationMethod.Biometric)
            .OrderByDescending(l => l.CreatedAt)
            .Select(l => new { l.ModelName, l.ModelVersion, l.ThresholdsJson, l.ReasonsJson, l.Provisional })
            .FirstOrDefaultAsync(cancellationToken);

        db.BiometricVerificationLogs.Add(new BiometricVerificationLog
        {
            OrgId = session.OrgId,
            BookingId = session.BookingId,
            GuestId = session.Booking.GuestId,
            Outcome = decided,
            Method = VerificationMethod.Operator,
            Attempts = session.BiometricAttempts,
            ModelName = automatic?.ModelName ?? OperatorModelName,
            ModelVersion = automatic?.ModelVersion ?? OperatorModelVersion,
            ThresholdsJson = automatic?.ThresholdsJson ?? "{}",
            ReasonsJson = automatic?.ReasonsJson ?? "[]",
            Provisional = automatic?.Provisional ?? false,
            DurationMs = null,
            OperatorUserId = string.IsNullOrWhiteSpace(operatorUserId) ? null : operatorUserId,
            OperatorNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            CreatedAt = now,
        });
    }

    /// <summary>
    /// E73/F01/US02/T02 (NF-195, D9): the evidence kept for the reviewer of the booking goes with the decision of an operator (the objects, then the rows marked <c>decided</c>), right
    /// after the decision is committed: the objects of the storage are no part of a transaction, and a row is marked deleted only once its object is gone. The decision is the
    /// operator's and stands whatever happens here: a failure is logged by its type, and the hourly purge deletes what is left (its sweep of the decided bookings). Whatever the
    /// flags say: a deletion is never behind a flag. With no token of the request: the decision is taken, a client that drops must not leave the evidence behind.
    /// </summary>
    private async Task DeleteEvidenceOfTheDecisionAsync(Guid orgId, Guid bookingId)
    {
        if (reviewEvidence is null)
            return;

        try
        {
            await reviewEvidence.DeleteForBookingAsync(orgId, bookingId, IdentityEvidenceDeletionReasons.Decided, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(
                "Verification of booking {BookingId} decided: its review evidence was not deleted ({ErrorType}); the hourly purge deletes it", bookingId, ex.GetType().Name);
        }
    }

    private async Task RecordDecisionAsync(
        GuestCheckInSession session,
        string action,
        string? operatorUserId,
        string? note,
        DateTime now,
        string? method = IdentityVerificationMethods.OnlineReview,
        IReadOnlyList<string>? channels = null)
    {
        if (!WorkbenchOn || register is null)
            return;

        var evidence = await db.IdentityReviewEvidences.AsNoTracking()
            .Where(e => e.OrgId == session.OrgId && e.BookingId == session.BookingId && e.DeletedAt == null && e.ExpiresAt > now
                        && e.Kind != IdentityEvidenceKind.DocumentReading)
            .OrderBy(e => e.CreatedAt)
            .Select(e => new { e.Kind, e.Source, e.ContentSha256, e.CreatedAt })
            .ToListAsync(CancellationToken.None);
        var guest = session.Booking.Guest;
        await register.AppendAsync(new IdentityRegisterAppend(
            session.OrgId,
            session.BookingId,
            session.Booking.PropertyId,
            action,
            method,
            operatorUserId,
            new IdentityRegisterPayload(
                guest is null ? null : $"{guest.FirstName} {guest.LastName}".Trim(),
                null,
                string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
                null,
                evidence.Select(e => new IdentityRegisterEvidence(
                    IdentityEvidenceKinds.Code(e.Kind), e.Source ?? IdentityEvidenceSources.CheckIn, e.ContentSha256 ?? string.Empty, e.CreatedAt)).ToList(),
                channels ?? []),
            now), CancellationToken.None);
    }

    private async Task CloseTodoAsync(Guid orgId, Guid bookingId, string? operatorUserId, CancellationToken cancellationToken)
    {
        if (activities is null)
            return;

        var type = nameof(ActivityType.IdentityVerification);
        var open = await db.InternalActivities
            .AsNoTracking()
            .Where(a => a.OrgId == orgId
                        && a.ActivityType == type
                        && a.EntityType == InternalActivity.BookingEntityType
                        && a.EntityId == bookingId
                        && a.CompletedAt == null)
            .Select(a => a.Id)
            .ToListAsync(cancellationToken);

        foreach (var id in open)
            await activities.CloseAsync(id, string.IsNullOrWhiteSpace(operatorUserId) ? InternalActivity.ClosedBySystem : operatorUserId, cancellationToken);
    }

    private DateTime UtcNow() => _clock.GetUtcNow().UtcDateTime;
}
