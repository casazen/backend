using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed class CheckInNoticeCleanup(
    AppDbContext db,
    IStayGuestService stayGuests,
    IInAppNotificationPublisher publisher,
    ILogger<CheckInNoticeCleanup> logger)
{
    private const int BatchSize = 250;

    public async Task RunAsync(DateTime now, CancellationToken ct)
    {
        var notifications = await db.InAppNotifications
            .Where(n => n.ArchivedAt == null && n.CreatedAt <= now && n.EntityId != null
                && (n.Type == PushTypes.GuestDataMissing || n.Type == PushTypes.VerificationRequired))
            .Select(n => new Notice(n.Id, n.OrgId, n.EntityId!.Value, n.Type == PushTypes.VerificationRequired, n.UserId))
            .ToListAsync(ct);
        var popups = await db.PopupAlerts
            .Where(a => a.DismissedAt == null && a.CreatedAt <= now && a.EntityType == PopupAlert.BookingEntityType
                && a.AlertType == AlertType.CheckInPending)
            .Select(a => new Notice(a.Id, a.OrgId, a.EntityId, false, null))
            .ToListAsync(ct);
        var todos = await db.InternalActivities
            .Where(a => a.CompletedAt == null && a.Status != InternalActivity.StatusCancelled && a.CreatedAt <= now
                && a.EntityType == InternalActivity.BookingEntityType && a.EntityId != null
                && (a.Action == ActivityAction.VerifyIdentity
                    || (a.Action == ActivityAction.StartCheckIn && a.Reason == ComplianceReasonCodes.GuestDataMissing)))
            .Select(a => new Notice(a.Id, a.OrgId, a.EntityId!.Value, a.Action == ActivityAction.VerifyIdentity, null))
            .ToListAsync(ct);

        var bookingIds = notifications.Concat(popups).Concat(todos).GroupBy(n => n.BookingId).ToDictionary(g => g.Key, g => g.ToList());
        var needed = new HashSet<(Guid OrgId, Guid BookingId, bool Verification)>();
        foreach (var batch in bookingIds.Keys.Chunk(BatchSize))
        {
            var bookings = await db.Bookings.AsNoTracking()
                .Where(b => batch.Contains(b.Id) && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt == null)
                .Include(b => b.Property)
                .Include(b => b.Guest)
                .ToListAsync(ct);
            var checkIns = bookings.Where(b => bookingIds[b.Id].Any(n => !n.Verification && n.OrgId == b.OrgId)).ToList();
            if (checkIns.Count > 0)
            {
                var records = await stayGuests.GetForBookingsAsync(checkIns, ct);
                foreach (var booking in checkIns)
                {
                    var guests = records[booking.Id];
                    if (!SwissGuestRecordRules.HasAllGuests(booking, guests) && !GuestCheckInReminderActions.NeedsDocument(booking, guests))
                        needed.Add((booking.OrgId, booking.Id, false));
                }
            }

            var reviews = bookings.Where(b => bookingIds[b.Id].Any(n => n.Verification && n.OrgId == b.OrgId))
                .ToDictionary(b => b.Id, b => b.OrgId);
            if (reviews.Count > 0)
            {
                var reviewIds = reviews.Keys.ToArray();
                var pending = await db.GuestCheckInSessions.Unanswered(db)
                    .Where(s => reviewIds.Contains(s.BookingId))
                    .Select(s => new { s.OrgId, s.BookingId })
                    .Distinct()
                    .ToListAsync(ct);
                foreach (var session in pending.Where(s => reviews[s.BookingId] == s.OrgId))
                    needed.Add((session.OrgId, session.BookingId, true));
            }
        }

        bool Obsolete(Notice notice) => !needed.Contains((notice.OrgId, notice.BookingId, notice.Verification));

        var archived = 0;
        var dismissals = 0;
        var closed = 0;
        var obsoleteNotifications = notifications.Where(Obsolete).ToList();
        foreach (var batch in obsoleteNotifications.Select(n => n.Id).Chunk(BatchSize))
        {
            archived += await db.InAppNotifications
                .Where(n => batch.Contains(n.Id) && n.ArchivedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(n => n.ArchivedAt, now)
                    .SetProperty(n => n.ReadAt, n => n.ReadAt ?? now), ct);
        }

        foreach (var batch in popups.Where(Obsolete).Select(n => n.Id).Chunk(BatchSize))
        {
            dismissals += await db.PopupAlerts.Where(a => batch.Contains(a.Id) && a.DismissedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(a => a.DismissedAt, now), ct);
        }

        foreach (var batch in todos.Where(Obsolete).Select(n => n.Id).Chunk(BatchSize))
        {
            closed += await db.InternalActivities.Where(a => batch.Contains(a.Id) && a.CompletedAt == null
                    && a.Status != InternalActivity.StatusCancelled)
                .ExecuteUpdateAsync(set => set.SetProperty(a => a.CompletedAt, now)
                    .SetProperty(a => a.ClosedBy, InternalActivity.ClosedBySystem)
                    .SetProperty(a => a.Status, InternalActivity.StatusCompleted), ct);
        }

        if (archived > 0)
        {
            foreach (var userId in obsoleteNotifications.Select(n => n.UserId!).Distinct(StringComparer.Ordinal))
                await publisher.PublishAsync(userId, null, null, ct);
        }

        if (archived + dismissals + closed > 0)
        {
            logger.LogInformation("Archived {Archived} obsolete check-in notifications, dismissed {Dismissed} popups and closed {Closed} tasks",
                archived, dismissals, closed);
        }
    }

    private sealed record Notice(Guid Id, Guid OrgId, Guid BookingId, bool Verification, string? UserId);
}
