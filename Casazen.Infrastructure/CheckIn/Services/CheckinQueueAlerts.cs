using Casazen.Core.Authorization;
using Casazen.Core.CheckIn.Entities;
using Casazen.Core.CheckIn.Services;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Operations.Contracts;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.CheckIn.Jobs;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.CheckIn.Services;

public sealed class CheckinQueueAlerts(
    AppDbContext db,
    IStayJourneyService journeys,
    INotificationPreferenceService preferences,
    IPushNotificationService pushNotifications,
    IEmailQueue emailQueue,
    IInAppNotificationPublisher notificationPublisher,
    IBackgroundJobClient jobs,
    PublicSiteLinks links,
    TimeProvider clock,
    ILogger<CheckinQueueAlerts> logger)
{
    private const string Tenant = AppDbContext.TenantQueryFilter;

    // The widest window that can block an arrival is 72 hours; a day more on each side covers the time zones of the properties.
    private const int ArrivalWindowDays = 5;

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> CandidatesAsync(CancellationToken ct)
    {
        var today = clock.TodayInRome();
        var from = today.AddDays(-1);
        var until = today.AddDays(ArrivalWindowDays);
        var arriving = await db.Bookings.IgnoreQueryFilters([Tenant]).AsNoTracking()
            .Where(b => AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt == null && b.ArrivedAt == null
                && b.CheckInDate >= from && b.CheckInDate < until)
            .Select(b => new { b.OrgId, b.Id })
            .ToListAsync(ct);
        var cases = await db.GuestCheckInSessions.IgnoreQueryFilters([Tenant]).AsNoTracking().Unanswered(db)
            .Where(s => s.Booking.CheckOutDate >= today && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(s.Booking.Status))
            .Select(s => new { s.OrgId, Id = s.BookingId })
            .ToListAsync(ct);
        return arriving.Concat(cases)
            .GroupBy(b => b.OrgId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Guid>)[.. g.Select(b => b.Id).Distinct()]);
    }

    public async Task<int> RaiseDueAsync(Guid orgId, IReadOnlyCollection<Guid> bookingIds, CancellationToken ct)
    {
        var due = await journeys.ForBookingsAsync(orgId, bookingIds, ct);
        if (due.Count == 0)
            return 0;
        var ids = due.Keys.ToList();
        var claimed = (await db.Set<CheckinQueueAlert>().IgnoreQueryFilters([Tenant]).AsNoTracking()
                .Where(a => a.OrgId == orgId && ids.Contains(a.BookingId))
                .Select(a => new { a.BookingId, a.Event })
                .ToListAsync(ct))
            .Select(a => (a.BookingId, a.Event)).ToHashSet();

        var raised = 0;
        foreach (var (bookingId, journey) in due)
        {
            foreach (var type in CheckinQueueEvents.Due(journey).Where(t => !claimed.Contains((bookingId, t))))
            {
                if (!await ClaimAsync(orgId, bookingId, type, ct))
                    continue;
                try
                {
                    await NotifyAsync(orgId, bookingId, type, ct);
                    raised++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Check-in queue: the alert {Type} of booking {BookingId} of org {OrgId} reached nobody, it is tried again at the next run",
                        type, bookingId, orgId);
                    await ReleaseAsync(orgId, bookingId, type, CancellationToken.None);
                }
            }
        }

        return raised;
    }

    public async Task DeliverDeferredAsync(Guid orgId, Guid bookingId, string type, string userId, NotificationChannels channels, CancellationToken ct)
    {
        var entry = await journeys.GetAsync(orgId, bookingId, ct);
        if (entry is null || !CheckinQueueEvents.Due(entry.Journey).Contains(type, StringComparer.Ordinal))
            return;
        var recipient = (await preferences.ResolveAsync(ContextOf(orgId, entry, type, atUtc: null, onlyUserId: userId), ct))
            .FirstOrDefault(r => string.Equals(r.UserId, userId, StringComparison.Ordinal));
        if (recipient is null)
            return;
        var now = channels & recipient.NowChannels & (NotificationChannels.MobilePush | NotificationChannels.Email);
        if (now != NotificationChannels.None)
            Send(orgId, entry, type, recipient.UserId, recipient.Email, now);
    }

    private async Task NotifyAsync(Guid orgId, Guid bookingId, string type, CancellationToken ct)
    {
        var entry = await journeys.GetAsync(orgId, bookingId, ct);
        if (entry is null)
            return;
        var recipients = await preferences.ResolveAsync(ContextOf(orgId, entry, type, clock.GetUtcNow().UtcDateTime, onlyUserId: null), ct);
        var failures = 0;
        foreach (var recipient in recipients)
        {
            try
            {
                await DeliverToAsync(orgId, entry, type, recipient, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures++;
                logger.LogError(ex, "Check-in queue: the alert {Type} of booking {BookingId} did not reach one person", type, bookingId);
            }
        }

        if (recipients.Count > 0 && failures == recipients.Count)
            throw new InvalidOperationException($"No person was told about the alert {type} of booking {bookingId}.");
    }

    private async Task DeliverToAsync(Guid orgId, StayJourneyEntry entry, string type, NotificationRecipient recipient, CancellationToken ct)
    {
        if (recipient.NowChannels.HasFlag(NotificationChannels.CounterOnly))
            await WriteBellAsync(orgId, entry.Booking.BookingId, type, recipient.UserId, ct);

        var now = recipient.NowChannels & (NotificationChannels.MobilePush | NotificationChannels.Email);
        if (now != NotificationChannels.None)
            Send(orgId, entry, type, recipient.UserId, recipient.Email, now);

        var deferred = recipient.DeferredChannels & (NotificationChannels.MobilePush | NotificationChannels.Email);
        if (deferred == NotificationChannels.None || recipient.DueAtUtc is not { } due)
            return;
        var at = new DateTimeOffset(DateTime.SpecifyKind(due, DateTimeKind.Utc));
        jobs.Schedule<CheckinQueueAlertJob>(
            job => job.DeliverAsync(orgId, entry.Booking.BookingId, type, recipient.UserId, deferred, CancellationToken.None), at);
    }

    private void Send(Guid orgId, StayJourneyEntry entry, string type, string userId, string email, NotificationChannels channels)
    {
        var booking = entry.Booking;
        var culture = EmailTemplates.DefaultCulture;
        if (channels.HasFlag(NotificationChannels.MobilePush))
        {
            var text = EmailTemplates.CheckinQueuePush(culture, type, booking.PropertyName, booking.Arrival);
            var route = type == CheckinQueueEvents.IdentityToVerify
                ? PushRoutes.BookingIdentityStep(booking.BookingId)
                : PushRoutes.CheckinQueueBooking(booking.BookingId);
            if (!pushNotifications.Enqueue(PushDeliveryKeys.CheckinQueue(booking.BookingId, type, userId), PushAudience.User(orgId, userId),
                    new PushNotificationPayload(text.Title, text.Body, type, booking.BookingId, route)))
                throw new InvalidOperationException($"The push about booking {booking.BookingId} could not be queued.");
        }

        if (!channels.HasFlag(NotificationChannels.Email) || !links.IsConfigured)
            return;
        var details = new CheckinQueueAlertDetails(booking.GuestName, booking.PropertyName, booking.BookingCode, booking.Arrival, booking.Departure,
            booking.GuestsExpected, booking.GuestsCompleted);
        var (content, template) = type == CheckinQueueEvents.IdentityToVerify
            ? (EmailTemplates.CheckinQueueIdentityToVerify(culture, details, links.HostBookingIdentity(booking.BookingId)),
                EmailTemplates.Names.CheckinQueueIdentityToVerify)
            : (EmailTemplates.CheckinQueueIncomplete(culture, details, links.HostCheckinQueue(booking.BookingId)), EmailTemplates.Names.CheckinQueueIncomplete);
        if (!emailQueue.Enqueue(email, content, template))
            logger.LogWarning("Check-in queue: the email {Type} of booking {BookingId} was not queued", type, booking.BookingId);
    }

    private async Task WriteBellAsync(Guid orgId, Guid bookingId, string type, string userId, CancellationToken ct)
    {
        var key = PushDeliveryKeys.CheckinQueue(bookingId, type, userId);
        if (await db.InAppNotifications.IgnoreQueryFilters([Tenant]).AsNoTracking().AnyAsync(n => n.DeliveryKey == key && n.UserId == userId, ct))
            return;

        var row = new InAppNotification
        {
            OrgId = orgId,
            UserId = userId,
            Type = type,
            EntityId = bookingId,
            DeliveryKey = key,
            CreatedAt = UtcDateTime.TruncateToMicroseconds(clock.GetUtcNow().UtcDateTime),
        };
        db.InAppNotifications.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (OrgTeamAccess.IsUniqueViolation(ex, InAppNotification.OncePerEventAndUserIndexName))
        {
            db.Entry(row).State = EntityState.Detached;
            return;
        }
        catch (Exception)
        {
            db.Entry(row).State = EntityState.Detached;
            throw;
        }

        try
        {
            await notificationPublisher.PublishAsync(userId, type, bookingId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Check-in queue: the real-time update of the bell failed for booking {BookingId}", bookingId);
        }
    }

    private async Task<bool> ClaimAsync(Guid orgId, Guid bookingId, string type, CancellationToken ct)
    {
        var row = new CheckinQueueAlert
        {
            OrgId = orgId,
            BookingId = bookingId,
            Event = type,
            RaisedAt = UtcDateTime.TruncateToMicroseconds(clock.GetUtcNow().UtcDateTime),
        };
        db.Set<CheckinQueueAlert>().Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (OrgTeamAccess.IsUniqueViolation(ex, CheckinQueueAlert.OncePerBookingAndEventIndexName))
        {
            return false;
        }
        finally
        {
            db.Entry(row).State = EntityState.Detached;
        }
    }

    private Task ReleaseAsync(Guid orgId, Guid bookingId, string type, CancellationToken ct) =>
        db.Set<CheckinQueueAlert>().IgnoreQueryFilters([Tenant])
            .Where(a => a.OrgId == orgId && a.BookingId == bookingId && a.Event == type)
            .ExecuteDeleteAsync(ct);

    private static NotificationEventContext ContextOf(Guid orgId, StayJourneyEntry entry, string type, DateTime? atUtc, string? onlyUserId) =>
        new(
            orgId,
            CheckinQueueEvents.PreferenceOf(type),
            entry.Booking.PropertyId,
            RequiredPermission: new NotificationPermission(
                OrgRoleCatalog.ShortRent, type == CheckinQueueEvents.IdentityToVerify ? HostPermissions.VerificationDecision : "booking.write"),
            OnlyUserId: onlyUserId,
            AtUtc: atUtc);
}
