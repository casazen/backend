using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.GuestPortal.Jobs;
using Casazen.Infrastructure.Notifications.Services;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.GuestPortal.Services;

public enum GuestExtraHostNotice { Requested, Reminder, Paid, Lapsed, Expired }

public sealed class GuestExtraHostAlerts(
    AppDbContext db,
    INotificationPreferenceService preferences,
    IPushNotificationService pushNotifications,
    IEmailQueue emailQueue,
    IInAppNotificationPublisher notificationPublisher,
    IAlertRouter alertRouter,
    IBackgroundJobClient jobs,
    PublicSiteLinks links,
    TimeProvider clock,
    ILogger<GuestExtraHostAlerts> logger)
{
    public const string PopupEntityType = "GuestExtraRequest";
    private const string Tenant = AppDbContext.TenantQueryFilter;
    private static readonly TimeSpan UrgentWithin = TimeSpan.FromHours(48);

    private sealed record Request(
        Guid OrgId, Guid OrderId, Guid PropertyId, string PropertyName, string BookingCode, string GuestName,
        DateTime CheckIn, DateTime CheckOut, int Guests, string ExtraName, int Quantity, decimal Amount, string Currency,
        GuestHostExtraStatus Status, DateTime? ServiceStartsAt, string? GuestNote, string? StandardTime = null);

    // Raised after the order is committed: the job reads it again, so a rolled back change never reaches the host.
    public void Raise(Guid orgId, Guid orderId, GuestExtraHostNotice notice)
    {
        try
        {
            jobs.Enqueue<GuestExtraHostAlertJob>(job => job.NotifyAsync(orgId, orderId, notice, CancellationToken.None));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The {Notice} notice of extra request {OrderId} of org {OrgId} was not queued", notice, orderId, orgId);
        }
    }

    public async Task NotifyAsync(Guid orgId, Guid orderId, GuestExtraHostNotice notice, CancellationToken ct)
    {
        var request = await LoadAsync(orgId, orderId, ct);
        if (request is null || !StillRelevant(request, notice))
            return;

        var recipients = await preferences.ResolveAsync(ContextOf(request, notice, atUtc: clock.GetUtcNow().UtcDateTime, onlyUserId: null), ct);
        var failures = new List<Exception>();
        foreach (var recipient in recipients)
        {
            try
            {
                await DeliverToAsync(request, notice, recipient, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The {Notice} notice of extra request {OrderId} of org {OrgId}: a person could not be told", notice, orderId, orgId);
                failures.Add(ex);
            }
        }
        if (failures.Count > 0)
            throw new AggregateException($"{failures.Count} of {recipients.Count} people were not told about extra request {orderId}", failures);
    }

    public async Task DeliverDeferredAsync(Guid orgId, Guid orderId, GuestExtraHostNotice notice, string userId,
        NotificationChannels channels, DateTime dueAtUtc, CancellationToken ct)
    {
        var request = await LoadAsync(orgId, orderId, ct);
        if (request is null || !StillRelevant(request, notice))
            return;

        var recipient = (await preferences.ResolveAsync(ContextOf(request, notice, atUtc: null, onlyUserId: userId), ct))
            .FirstOrDefault(r => string.Equals(r.UserId, userId, StringComparison.Ordinal));
        if (recipient is null)
            return;
        var due = channels & recipient.NowChannels & (NotificationChannels.MobilePush | NotificationChannels.Email);
        if (due != NotificationChannels.None)
            await SendHeldChannelsAsync(request, notice, recipient.UserId, recipient.Email, due, claimedAtUtc: dueAtUtc, ct);
    }

    // Once the host has decided, the pop-up and the bell entries asking for a decision are no longer to do.
    public async Task ResolveAsync(Guid orgId, Guid orderId, CancellationToken ct)
    {
        try
        {
            var now = clock.GetUtcNow().UtcDateTime;
            await db.PopupAlerts.IgnoreQueryFilters([Tenant])
                .Where(a => a.OrgId == orgId && a.EntityId == orderId && a.AlertType == AlertType.GuestExtraRequest && a.DismissedAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(a => a.DismissedAt, now), ct);
            await db.InAppNotifications.IgnoreQueryFilters([Tenant])
                .Where(n => n.OrgId == orgId && n.EntityId == orderId && n.ReadAt == null &&
                    (n.Type == PushTypes.GuestExtraRequested || n.Type == PushTypes.GuestExtraReminder))
                .ExecuteUpdateAsync(set => set.SetProperty(n => n.ReadAt, now), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The notices of extra request {OrderId} of org {OrgId} were not closed", orderId, orgId);
        }
    }

    private async Task DeliverToAsync(Request request, GuestExtraHostNotice notice, NotificationRecipient recipient, CancellationToken ct)
    {
        if (recipient.NowChannels.HasFlag(NotificationChannels.CounterOnly))
        {
            await WriteBellAsync(request, notice, recipient.UserId, ct);
            if (notice is GuestExtraHostNotice.Requested or GuestExtraHostNotice.Reminder)
                await RaisePopupAsync(request, recipient.UserId, ct);
        }

        var now = recipient.NowChannels & (NotificationChannels.MobilePush | NotificationChannels.Email);
        if (now != NotificationChannels.None)
            await SendHeldChannelsAsync(request, notice, recipient.UserId, recipient.Email, now, claimedAtUtc: null, ct);

        if (recipient.DeferredChannels == NotificationChannels.None || recipient.DueAtUtc is not { } due)
            return;
        var deferred = recipient.DeferredChannels & (NotificationChannels.MobilePush | NotificationChannels.Email);
        var claimedEmail = false;
        if (deferred.HasFlag(NotificationChannels.Email))
        {
            claimedEmail = await SlotFor(request, notice, recipient.UserId).ClaimAsync(due, ct);
            if (!claimedEmail)
                deferred &= ~NotificationChannels.Email;
        }
        if (deferred == NotificationChannels.None)
            return;
        try
        {
            var at = new DateTimeOffset(DateTime.SpecifyKind(due, DateTimeKind.Utc));
            jobs.Schedule<GuestExtraHostAlertJob>(job => job.DeliverAsync(request.OrgId, request.OrderId, notice, recipient.UserId, deferred, due,
                CancellationToken.None), at);
        }
        catch (Exception) when (claimedEmail)
        {
            await SlotFor(request, notice, recipient.UserId).ReleaseAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task SendHeldChannelsAsync(Request request, GuestExtraHostNotice notice, string userId, string email,
        NotificationChannels channels, DateTime? claimedAtUtc, CancellationToken ct)
    {
        var culture = EmailTemplates.DefaultCulture;
        var cents = (int)Math.Round(request.Amount * 100m, MidpointRounding.AwayFromZero);
        if (channels.HasFlag(NotificationChannels.MobilePush))
        {
            var type = TypeOf(notice);
            var text = EmailTemplates.HostGuestExtraPush(culture, type, request.ExtraName, request.PropertyName, request.ServiceStartsAt, cents, request.Currency);
            if (!pushNotifications.Enqueue(PushDeliveryKeys.GuestExtraRequest(request.OrderId, type, userId), PushAudience.User(request.OrgId, userId),
                    new PushNotificationPayload(text.Title, text.Body, type, request.OrderId, PushRoutes.GuestExtraRequest(request.OrderId))))
                throw new InvalidOperationException($"The push about extra request {request.OrderId} could not be queued.");
        }

        if (!channels.HasFlag(NotificationChannels.Email) || !links.IsConfigured)
            return;
        var slot = SlotFor(request, notice, userId);
        if (claimedAtUtc is null && !await slot.ClaimAsync(clock.GetUtcNow().UtcDateTime, ct))
            return;

        var details = new HostGuestExtraDetails(request.GuestName, request.ExtraName, request.Quantity, cents, request.Currency,
            request.PropertyName, request.BookingCode, request.CheckIn, request.CheckOut, request.Guests, request.ServiceStartsAt, request.GuestNote,
            request.StandardTime);
        var (content, template) = notice switch
        {
            GuestExtraHostNotice.Requested or GuestExtraHostNotice.Reminder => (EmailTemplates.HostGuestExtraRequest(culture, details,
                notice == GuestExtraHostNotice.Reminder, links.HostGuestExtraRequest(request.OrderId, "approve"),
                links.HostGuestExtraRequest(request.OrderId, "decline")), EmailTemplates.Names.HostGuestExtraRequest),
            GuestExtraHostNotice.Paid => (EmailTemplates.HostGuestExtraOutcome(culture, details, HostGuestExtraOutcome.Paid,
                links.HostGuestExtraRequest(request.OrderId)), EmailTemplates.Names.HostGuestExtraOutcome),
            GuestExtraHostNotice.Lapsed => (EmailTemplates.HostGuestExtraOutcome(culture, details, HostGuestExtraOutcome.Lapsed,
                links.HostGuestExtraRequest(request.OrderId)), EmailTemplates.Names.HostGuestExtraOutcome),
            _ => (EmailTemplates.HostGuestExtraOutcome(culture, details, HostGuestExtraOutcome.Expired,
                links.HostGuestExtraRequest(request.OrderId)), EmailTemplates.Names.HostGuestExtraOutcome),
        };
        if (!emailQueue.Enqueue(email, content, template))
            await slot.ReleaseAsync(ct);
    }

    private async Task WriteBellAsync(Request request, GuestExtraHostNotice notice, string userId, CancellationToken ct)
    {
        var type = TypeOf(notice);
        var key = PushDeliveryKeys.GuestExtraRequest(request.OrderId, type, userId);
        if (await db.InAppNotifications.IgnoreQueryFilters([Tenant]).AsNoTracking().AnyAsync(n => n.DeliveryKey == key && n.UserId == userId, ct))
            return;

        var row = new InAppNotification
        {
            OrgId = request.OrgId,
            UserId = userId,
            Type = type,
            EntityId = request.OrderId,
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
            await notificationPublisher.PublishAsync(userId, type, request.OrderId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Extra request {OrderId}: the real-time update of the bell failed", request.OrderId);
        }
    }

    private Task RaisePopupAsync(Request request, string userId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var urgency = request.ServiceStartsAt is { } at && at - now <= UrgentWithin ? AlertUrgency.High : AlertUrgency.Normal;
        return alertRouter.RouteAlertAsync(AlertType.GuestExtraRequest, request.OrderId, PopupEntityType, userId, urgency,
            request.ServiceStartsAt, ct);
    }

    private async Task<Request?> LoadAsync(Guid orgId, Guid orderId, CancellationToken ct)
    {
        var request = await (from order in db.GuestHostExtraOrders.IgnoreQueryFilters([Tenant]).AsNoTracking()
                             join booking in db.Bookings.IgnoreQueryFilters([Tenant]).AsNoTracking() on order.BookingId equals booking.Id
                             where order.OrgId == orgId && order.Id == orderId && booking.OrgId == orgId && order.NeedsApproval
                             select new
                             {
                                 Request = new Request(order.OrgId, order.Id, booking.PropertyId, booking.Property.Name, booking.BookingCode,
                                     booking.Guest.FirstName + " " + booking.Guest.LastName, booking.CheckInDate, booking.CheckOutDate,
                                     booking.NumberOfGuests, order.Name, order.Quantity, order.Amount, order.Currency, order.Status,
                                     order.ServiceStartsAt, order.GuestNote, null),
                                 order.AgreedCalendar,
                                 booking.Property.CheckInFrom,
                                 booking.Property.CheckOutBy,
                             })
            .FirstOrDefaultAsync(ct);
        if (request is null)
            return null;
        var standard = request.AgreedCalendar switch
        {
            GuestHostExtraCalendar.EarlyCheckIn => request.CheckInFrom ?? BookingFlowRules.FallbackCheckInTime,
            GuestHostExtraCalendar.LateCheckOut => request.CheckOutBy ?? BookingFlowRules.FallbackCheckOutTime,
            _ => (TimeOnly?)null,
        };
        return request.Request with
        {
            BookingCode = BookingCodes.Format(request.Request.BookingCode),
            GuestName = request.Request.GuestName.Trim(),
            StandardTime = standard?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    private static bool StillRelevant(Request request, GuestExtraHostNotice notice) => notice switch
    {
        GuestExtraHostNotice.Requested or GuestExtraHostNotice.Reminder => request.Status == GuestHostExtraStatus.Requested,
        GuestExtraHostNotice.Paid => request.Status is GuestHostExtraStatus.Paid or GuestHostExtraStatus.Fulfilled,
        _ => request.Status == GuestHostExtraStatus.Cancelled,
    };

    public static string TypeOf(GuestExtraHostNotice notice) => notice switch
    {
        GuestExtraHostNotice.Reminder => PushTypes.GuestExtraReminder,
        GuestExtraHostNotice.Paid => PushTypes.GuestExtraPaid,
        GuestExtraHostNotice.Lapsed => PushTypes.GuestExtraLapsed,
        GuestExtraHostNotice.Expired => PushTypes.GuestExtraExpired,
        _ => PushTypes.GuestExtraRequested,
    };

    private EmailDeliverySlot SlotFor(Request request, GuestExtraHostNotice notice, string userId) =>
        new(db, request.OrgId, userId, $"guest-extra:{request.OrderId:N}:{notice}");

    private static NotificationEventContext ContextOf(Request request, GuestExtraHostNotice notice, DateTime? atUtc, string? onlyUserId) =>
        new(request.OrgId,
            notice is GuestExtraHostNotice.Requested or GuestExtraHostNotice.Reminder
                ? NotificationEventType.GuestExtraRequest : NotificationEventType.GuestExtraOutcome,
            request.PropertyId,
            RequiredPermission: new NotificationPermission(OrgRoleCatalog.ShortRent, "booking.write"),
            OnlyUserId: onlyUserId,
            AtUtc: atUtc);
}
