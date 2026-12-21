using System.Security.Cryptography;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed class ManualCheckInRelease(AppDbContext db, IStayGuestService guests, IAccessCodeService codes,
    ICheckInWizardService wizard, IDomainEventRecorder events, IFeatureFlags flags, TimeProvider clock, IEmailQueue emails) : IEventHandler<DomainEvent>
{
    public async Task<DateTime?> ReleasedAtAsync(Guid orgId, Guid bookingId, CancellationToken ct) =>
        await db.AccessCodeReleaseLogs.Where(r => r.OrgId == orgId && r.BookingId == bookingId &&
            r.Channel == AccessCodeReleaseChannels.Operator).OrderByDescending(r => r.ReleasedAt)
            .Select(r => (DateTime?)r.ReleasedAt).FirstOrDefaultAsync(ct);

    public async Task<string?> IdentityActionAsync(Guid orgId, Guid bookingId, CancellationToken ct)
    {
        var latest = await db.BiometricVerificationLogs.AsNoTracking()
            .Where(l => l.OrgId == orgId && l.BookingId == bookingId)
            .OrderByDescending(l => l.CreatedAt)
            .Select(l => (BiometricOutcome?)l.Outcome).FirstOrDefaultAsync(ct);
        if (latest == BiometricOutcome.Accept)
            return null;

        var operatorReview = await db.GuestCheckInSessions.Where(s => s.OrgId == orgId && s.BookingId == bookingId)
            .Unanswered(db).AnyAsync(ct);
        return operatorReview ? "operator" : "guest";
    }

    public async Task<bool> IsArrivalCodeAvailableAsync(Guid orgId, Guid bookingId, CancellationToken ct) =>
        await codes.GetArrivalCodeAsync(orgId, bookingId, ct) is not null;

    public async Task<string> ConfirmAsync(HostScope scope, Guid id, string operatorId, CancellationToken ct)
    {
        if (!flags.IsEnabled(FeatureFlags.CheckInFollowUp) || !flags.IsEnabled(FeatureFlags.CheckInIdentityVerification))
            return "unavailable";

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.VerificationPhotoRequest, id.ToString("N")));
        var booking = await db.Bookings.Where(b => b.Id == id && b.OrgId == scope.OrgId)
            .InScope(scope).Where(OpenableStayRules.CanOpen).Include(b => b.Property).Include(b => b.Guest).SingleOrDefaultAsync(ct);
        if (booking is null) return "not_found";
        if (booking.Status is not (BookingStatus.Confirmed or BookingStatus.CheckedIn) || booking.NoShowAt != null ||
            booking.CheckOutDate <= clock.TodayInRome() || booking.Guest.DataAnonymizedDate != null)
            return "unavailable";
        var readiness = await wizard.GetStateAsync(id, ct);
        if (!SwissGuestRecordRules.HasAllGuests(booking, readiness.Guests) ||
            readiness.Issues.Any(issue => issue.Blocking || issue.Code == CheckInIssueCodes.GuestFieldRequired)) return "guest_data";
        if (await codes.GetHoldReasonAsync(id, ct) is not null) return "hold";
        if (!await db.PropertyAccessCodes.AnyAsync(c => c.OrgId == scope.OrgId && c.PropertyId == booking.PropertyId, ct))
            return "no_code";

        var latest = await db.BiometricVerificationLogs.Where(v => v.BookingId == id && v.OrgId == scope.OrgId)
            .OrderByDescending(v => v.CreatedAt).FirstOrDefaultAsync(ct);
        if (latest?.Outcome is BiometricOutcome.Reject or BiometricOutcome.Escalate ||
            await db.GuestCheckInSessions.Unanswered(db).AnyAsync(s => s.BookingId == id && s.OrgId == scope.OrgId, ct))
            return "review";

        var key = $"manual-check-in:{id:N}";
        if (await db.AccessCodeReleaseLogs.AnyAsync(r => r.OrgId == scope.OrgId && r.BookingId == id &&
                r.Channel == AccessCodeReleaseChannels.Operator, ct))
            return latest?.Outcome == BiometricOutcome.Accept ? "accepted" : "review";
        var now = clock.GetUtcNow().UtcDateTime;
        var session = await db.GuestCheckInSessions.Where(s => s.BookingId == id && s.OrgId == scope.OrgId)
            .OrderByDescending(s => s.Status == GuestCheckInSessionStatus.Completo || s.Status == GuestCheckInSessionStatus.AlloggiatiInviato)
            .ThenByDescending(s => s.CreatedAt).FirstOrDefaultAsync(ct);
        if (session is null)
        {
            session = new GuestCheckInSession
            {
                OrgId = scope.OrgId,
                BookingId = id,
                TokenHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                CreatedAt = now,
                ExpiresAt = now
            };
            db.GuestCheckInSessions.Add(session);
        }
        if (!session.IsCompleted)
        {
            session.Status = GuestCheckInSessionStatus.Completo;
            session.CompletedAt = now;
            session.UpdatedAt = now;
        }


        if (latest?.Outcome != BiometricOutcome.Accept)
        {
            db.BiometricVerificationLogs.Add(new BiometricVerificationLog
            {
                BookingId = id,
                OrgId = scope.OrgId,
                GuestId = booking.GuestId,
                Outcome = BiometricOutcome.Accept,
                Method = VerificationMethod.Operator,
                ModelName = "operator",
                ModelVersion = "n/a",
                OperatorUserId = operatorId,
                CreatedAt = clock.GetUtcNow().UtcDateTime
            });
            events.Record(DomainEventType.IdVerificationCompleted, id,
                new IdVerificationCompletedPayload(id, booking.PropertyId, IdVerificationMethods.Operator), orgId: scope.OrgId);
        }
        db.AccessCodeReleaseLogs.Add(new AccessCodeReleaseLog
        {
            OrgId = scope.OrgId,
            BookingId = id,
            Channel = AccessCodeReleaseChannels.Operator,
            ReleasedAt = now
        });
        events.Record(DomainEventType.ManualCheckInRelease, id, new { bookingId = id, operatorId }, key, scope.OrgId);
        await db.SaveChangesAsync(ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return "accepted";
    }

    public async Task HandleAsync(DomainEvent domainEvent, CancellationToken ct)
    {
        if (domainEvent.Type != DomainEventType.ManualCheckInRelease) return;
        var booking = await db.Bookings.AsNoTracking().Include(b => b.Property).Include(b => b.Guest)
            .Where(OpenableStayRules.CanOpen).SingleOrDefaultAsync(b => b.Id == domainEvent.EntityId && b.OrgId == domainEvent.OrgId, ct);
        if (booking is null || booking.CheckOutDate <= clock.TodayInRome() || booking.Guest.DataAnonymizedDate != null ||
            !AutopilotContacts.IsUsableEmail(booking.Guest.Email) ||
            !flags.IsEnabled(FeatureFlags.CheckInIdentityVerification) ||
            !SwissGuestRecordRules.HasAllGuests(booking, await guests.GetForBookingAsync(booking, ct))) return;
        var code = await codes.GetReleasableCodeAsync(booking.Id, AccessCodeReleaseChannels.Email, ct);
        if (code is null) return;
        if (await db.AccessCodeReleaseLogs.AnyAsync(r => r.OrgId == booking.OrgId && r.BookingId == booking.Id
            && (r.Channel == AccessCodeReleaseChannels.ArrivalEmail ||
                (r.Channel == AccessCodeReleaseChannels.Email && r.ReleasedAt >= domainEvent.OccurredAt)), ct)) return;
        var language = await db.GuestCheckInSessions.Where(s => s.BookingId == booking.Id && s.Language != null)
            .OrderByDescending(s => s.CreatedAt).Select(s => s.Language).FirstOrDefaultAsync(ct);
        var content = EmailTemplates.GuestAccessCode(EmailTemplates.GuestAccessCodeCulture(language),
            booking.Guest.FirstName, booking.Property.Name, booking.CheckInDate, code) with
        { IdempotencyKey = $"manual-check-in/{domainEvent.Id:N}" };
        if (!emails.Enqueue(booking.Guest.Email, content, EmailTemplates.Names.GuestAccessCode))
            throw new InvalidOperationException("Manual check-in email could not be queued.");
        await codes.RecordReleaseAsync(booking.Id, AccessCodeReleaseChannels.Email, ct);
    }
}
