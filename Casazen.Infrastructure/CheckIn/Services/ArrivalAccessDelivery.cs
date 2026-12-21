using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed class ArrivalAccessDelivery(
    AppDbContext db,
    IFeatureFlags flags,
    IAccessCodeService accessCodes,
    IEmailQueue emails,
    IMessageReplyService messages,
    IGuestEmailLanguageProvider languages,
    IMemoryCache attempts,
    TimeProvider clock,
    ILogger<ArrivalAccessDelivery> logger)
{
    public async Task RunAsync(CancellationToken ct)
    {
        if (!flags.IsEnabled(FeatureFlags.ScheduledArrivalAccess))
            return;

        await using var runLock = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(
            db, PostgresAdvisoryLocks.Scope.ArrivalAccessDelivery, nameof(ArrivalAccessDelivery), ct);
        if (runLock is null)
            return;

        var now = clock.GetUtcNow().UtcDateTime;
        var today = clock.TodayInRome();
        var firstArrival = today.AddDays(-1);
        var lastArrival = today.AddDays(1);
        var bookings = await db.Bookings.AsNoTracking().Where(OpenableStayRules.CanOpen)
            .Where(b => b.NoShowAt == null && b.Guest.DataAnonymizedDate == null
                && (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn)
                && b.CheckInDate >= firstArrival && b.CheckInDate <= lastArrival
                && db.PropertyAccessCodes.Any(c => c.OrgId == b.OrgId && c.PropertyId == b.PropertyId))
            .Include(b => b.Property)
            .Include(b => b.Guest)
            .ToListAsync(ct);

        var agreements = await AgreedStayTimes.ForBookingsAsync(db.GuestHostExtraOrders, bookings.Select(b => b.Id), ct);
        foreach (var booking in bookings)
        {
            if (ArrivalAccessRules.StartsAt(booking, agreements) > now ||
                ArrivalAccessRules.LocalDate(booking, now) != DateOnly.FromDateTime(booking.CheckInDate))
                continue;

            var attempt = (nameof(ArrivalAccessDelivery), booking.Id);
            if (attempts.TryGetValue(attempt, out _))
                continue;
            try
            {
                // A concurrent cancellation or no-show must finish before the final access check and delivery.
                await using var stayLock = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(
                    db, PostgresAdvisoryLocks.Scope.BookingCancellation, booking.Id.ToString("N"), ct);
                if (stayLock is null)
                    continue;

                attempts.Set(attempt, true, TimeSpan.FromMinutes(5));
                await DeliverAsync(booking, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Provider exceptions can contain the message body.
                logger.LogWarning("Arrival access delivery for booking {BookingId} could not run ({ErrorType})",
                    booking.Id, ex.GetType().Name);
            }
        }
    }

    private async Task DeliverAsync(Booking booking, CancellationToken ct)
    {
        var releases = await db.AccessCodeReleaseLogs.AsNoTracking()
            .Where(l => l.OrgId == booking.OrgId && l.BookingId == booking.Id)
            .Select(l => l.Channel).ToListAsync(ct);
        var emailSent = releases.Contains(AccessCodeReleaseChannels.Email) || releases.Contains(AccessCodeReleaseChannels.ArrivalEmail);
        var chatSent = releases.Contains(AccessCodeReleaseChannels.PortalChat) || releases.Contains(AccessCodeReleaseChannels.ArrivalChat);
        if (emailSent && chatSent)
            return;

        var code = await accessCodes.GetArrivalCodeAsync(booking.OrgId, booking.Id, ct);
        if (string.IsNullOrWhiteSpace(code))
            return;

        var culture = await languages.CultureOrAsync(booking.OrgId, booking.Id, EmailTemplates.DefaultCulture, cancellationToken: ct);
        var emailUsable = AutopilotContacts.IsUsableEmail(booking.Guest.Email);
        var chatKey = $"arrival-access-{booking.Id:N}";
        if (!emailSent && emailUsable)
        {
            try
            {
                var content = EmailTemplates.GuestArrivalAccessCode(culture, booking.Guest.FirstName, booking.Property.Name, code)
                    with
                { IdempotencyKey = $"arrival-access/{booking.Id:N}" };
                if (emails.Enqueue(booking.Guest.Email, content, EmailTemplates.Names.GuestAccessCode))
                    await accessCodes.RecordReleaseAsync(booking.Id, AccessCodeReleaseChannels.ArrivalEmail, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Arrival email for booking {BookingId} could not be queued ({ErrorType})",
                    booking.Id, ex.GetType().Name);
            }
        }

        var scope = new HostScope(booking.OrgId);
        var contact = await messages.ChooseChannelAsync(scope, booking.Id, ct);
        var text = string.Format(culture, EmailTexts.Get("GuestArrivalAccess_Body", culture), booking.Property.Name)
            + $"\n{code}\n" + EmailTexts.Get("GuestArrivalAccess_Action", culture);
        var thread = contact.ThreadKey;
        if (thread is null && flags.IsEnabled(FeatureFlags.GuestPortal))
            thread = MessageThreadKey.ForDirect(booking.Id);

        if (!chatSent && thread is { } chatThread)
        {
            var result = await messages.ReplyAsync(scope, chatThread, text, chatKey, null, MessageOrigin.Automation, null, ct);
            if (result.State == OtaMessageDeliveryState.Sent)
                await accessCodes.RecordReleaseAsync(booking.Id, AccessCodeReleaseChannels.ArrivalChat, ct);
        }
        if (!emailSent && !emailUsable && contact.Channel == MessageContactChannel.Email)
        {
            var result = await messages.StartConversationAsync(scope, booking.Id, text, chatKey, null, MessageOrigin.Automation, ct);
            if (result.State == OtaMessageDeliveryState.Sent)
                await accessCodes.RecordReleaseAsync(booking.Id, AccessCodeReleaseChannels.ArrivalEmail, ct);
        }
    }
}
