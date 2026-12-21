using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Web.BackgroundJobs;

/// <summary>
/// Daily 08:00 UTC job that emails guests a tokenized check-in link (AC2, US-020). Targets confirmed stays starting
/// within <c>CheckIn:SendWindowDays</c> and checked-in stays not yet checked out, when the guest data still has to be
/// collected.
/// </summary>
/// <remarks>
/// CO-09: first expires the links past their validity (A5-27), so an expired link never blocks a new one; a stay is
/// skipped while it has a usable link (open and not expired, whatever happened to its email: the host sees a failed
/// email and can resend it or copy the link), a completed check-in, a communication sent or declared sent, or complete
/// guest data (entered by the host). The email goes through <see cref="IGuestCheckInLinkEmailQueue"/>, which records
/// its real outcome on the session: a failed email no longer expires the link (A5-26). A second stage sends, on the two preceding days, the
/// reminder of the data still missing just before arrival (NF-40, <c>CheckIn:ReminderDaysBefore</c>).
/// E23/F01/US01/T01, T02 (NF-122): a stay with no e-mail address (one from a portal) is handed to <see cref="ICheckInLinkDeliveryService"/>, which tries the portal chat and the
/// contact of the guest where their flags are on and always records where the link stands; the first stage then queues no e-mail for a link the service took over, and the
/// reminder leaves such a stay alone (a new link would replace the one the guest already has).
/// E23/F02/US01/T01 (NF-122): a stay confirmed while its check-in window was already open got its link in the confirmation e-mail (<see cref="BookingNotifier"/>, the same session and
/// lifetime as here): that session is a usable link, so the first stage skips the stay and queues no second e-mail; a stay confirmed beyond the window is still sent its link here, on
/// the day the window opens.
/// </remarks>
public class GuestCheckInSendJob(
    AppDbContext db,
    IGuestCheckInService checkInService,
    IGuestCheckInLinkEmailQueue linkEmails,
    IStayGuestService stayGuests,
    PublicSiteLinks publicSiteLinks,
    IOptions<GuestCheckInOptions> options,
    ILogger<GuestCheckInSendJob> logger,
    TimeProvider? timeProvider = null,
    ICheckInLinkDeliveryService? deliveries = null,
    IBookingFlowSettingsService? flowSettings = null,
    IFeatureFlags? flags = null,
    IIdentityVerificationFlowService? verification = null,
    IOptions<EmailOptions>? emailOptions = null,
    IConfiguration? configuration = null)
{
    private bool FollowUpEnabled => flags?.IsEnabled(FeatureFlags.CheckInFollowUp) == true;

    private static readonly GuestCheckInSessionStatus[] OpenStatuses =
    [
        GuestCheckInSessionStatus.Inviato,
        GuestCheckInSessionStatus.InCompilazione,
    ];

    private static readonly GuestCheckInSessionStatus[] CompletedStatuses =
    [
        GuestCheckInSessionStatus.Completo,
        GuestCheckInSessionStatus.AlloggiatiInviato,
    ];

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public async Task ExecuteAsync()
    {
        if (!publicSiteLinks.IsConfigured)
        {
            logger.LogError("Guest check-in links not sent: App:PublicSiteBaseUrl is missing or invalid");
            return;
        }

        await checkInService.ExpireStaleSessionsAsync();

        var orgIds = await CommercialModuleAccess.EligibleIdsAsync(db.Orgs, "identification", configuration);
        var now = _clock.GetUtcNow().UtcDateTime;
        var today = _clock.TodayInRome();
        var windowEnd = today.AddDays(flowSettings is null ? options.Value.SendWindowDays : Math.Max(options.Value.SendWindowDays, MaxLinkDays));

        var bookings = await db.Bookings
            .AsNoTracking()
            .Include(b => b.Property)
            .Include(b => b.Guest)
            .Where(b => orgIds.Contains(b.OrgId))
            .Where(b =>
                (b.Status == BookingStatus.Confirmed &&
                 b.CheckInDate >= today &&
                 b.CheckInDate <= windowEnd) ||
                (b.Status == BookingStatus.CheckedIn &&
                 b.CheckOutDate >= today))
            .ToListAsync();

        var flows = await FlowsOfAsync(bookings);
        bookings = bookings
            .Where(b => b.Status == BookingStatus.CheckedIn
                ? SendsLinks(flows, b.OrgId)
                : SendsLinks(flows, b.OrgId) && b.CheckInDate <= today.AddDays(DaysBefore(flows, b.OrgId)))
            .ToList();

        var actionReminders = options.Value.ReminderDaysBefore > 0 && emailOptions?.Value.IsConfigured != false
            ? await RemindGuestActionsAsync(bookings, today, now)
            : new HashSet<Guid>();

        var initialLinks = bookings.Where(b => !actionReminders.Contains(b.Id)).ToList();
        if (initialLinks.Count > 0)
            await SendLinksAsync(initialLinks, now);

        await RemindAsync(today, now, actionReminders, orgIds);
    }

    private int MaxLinkDays => Math.Clamp(
        options.Value.SessionLifetimeDays,
        GuestCheckInOptions.MinSessionLifetimeDays,
        GuestCheckInOptions.MaxSessionLifetimeDays);

    private async Task<IReadOnlyDictionary<Guid, BookingFlowSettingsView>?> FlowsOfAsync(IReadOnlyCollection<Booking> bookings) =>
        flowSettings is null || bookings.Count == 0
            ? null
            : await flowSettings.GetManyAsync(bookings.Select(b => b.OrgId).ToList());

    private static bool SendsLinks(IReadOnlyDictionary<Guid, BookingFlowSettingsView>? flows, Guid orgId) =>
        flows is null || !flows.TryGetValue(orgId, out var flow) || flow.SendsCheckInLink;

    private int DaysBefore(IReadOnlyDictionary<Guid, BookingFlowSettingsView>? flows, Guid orgId) =>
        flows is not null && flows.TryGetValue(orgId, out var flow) ? flow.CheckInLinkDaysBefore : options.Value.SendWindowDays;

    private async Task SendLinksAsync(List<Booking> bookings, DateTime now)
    {
        var bookingIds = bookings.Select(b => b.Id).ToList();

        var coveredBookingIds = await db.GuestCheckInSessions
            .Where(s =>
                bookingIds.Contains(s.BookingId) &&
                (CompletedStatuses.Contains(s.Status) ||
                 (OpenStatuses.Contains(s.Status) && s.ExpiresAt >= now)))
            .Select(s => s.BookingId)
            .Distinct()
            .ToListAsync();

        var completedReportBookingIds = await db.AlloggiatiWebReports
            .Where(r =>
                bookingIds.Contains(r.BookingId) &&
                (r.Status == AlloggiatiWebStatus.Inviato ||
                 r.Status == AlloggiatiWebStatus.InviatoManualmente))
            .Select(r => r.BookingId)
            .Distinct()
            .ToListAsync();

        var candidates = bookings
            .Where(b => !coveredBookingIds.Contains(b.Id) && !completedReportBookingIds.Contains(b.Id))
            .ToList();
        if (candidates.Count == 0)
            return;

        var withOperator = await VerificationHandOff.BookingsWithOperatorAsync(db, candidates.Select(b => b.Id).ToList(), CancellationToken.None);
        candidates = candidates.Where(b => !withOperator.Contains(b.Id)).ToList();
        if (candidates.Count == 0)
            return;

        var guestsByBooking = await stayGuests.GetForBookingsAsync(candidates);

        foreach (var booking in candidates)
        {
            if (SwissGuestRecordRules.HasAllGuests(booking, guestsByBooking[booking.Id]))
                continue;

            try
            {
                var link = await checkInService.IssueLinkAsync(booking.Id, booking.OrgId);

                // E23/F01/US01/T01: a stay with no e-mail address is handed to the delivery service, which records where the link stands and, where the flags of the portal chat and of
                // the contact of the guest are on, takes it to the guest. A link it took over needs no e-mail from here (it queues one itself when it finds an address); any other
                // goes on as it always did, and the failed e-mail (no recipient) is what the host sees on the session.
                if (deliveries is not null && string.IsNullOrWhiteSpace(booking.Guest?.Email))
                {
                    var delivery = await deliveries.DeliverAsync(booking.Id, link);
                    if (delivery.IsAutomatic)
                    {
                        logger.LogInformation(
                            "Check-in link issued for booking {BookingId}, delivery {State} by {Channel}", booking.Id, delivery.State, delivery.Channel);
                        continue;
                    }
                }

                var email = await linkEmails.QueueAsync(link.SessionId, link.Token);
                logger.LogInformation(
                    "Check-in link issued for booking {BookingId}, email {EmailStatus}", booking.Id, email.Status);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to issue the check-in link for booking {BookingId}", booking.Id);
            }
        }
    }

    private async Task<HashSet<Guid>> RemindGuestActionsAsync(IReadOnlyList<Booking> bookings, DateTime today, DateTime now)
    {
        var limit = today.AddDays(FollowUpEnabled ? 2 : options.Value.ReminderDaysBefore);
        var candidates = bookings.Where(b => b.NoShowAt is null && b.CheckInDate <= limit
            && AutopilotContacts.IsUsableEmail(b.Guest?.Email)).ToList();
        var handled = new HashSet<Guid>();
        if (candidates.Count == 0)
            return handled;

        var ids = candidates.Select(b => b.Id).ToList();
        var startOfToday = RomeCalendar.StartOfDayUtc(today);
        var guests = await stayGuests.GetForBookingsAsync(candidates);
        var sessions = (await db.GuestCheckInSessions.AsNoTracking()
            .Include(s => s.Booking).ThenInclude(b => b.Property)
            .Include(s => s.Booking).ThenInclude(b => b.Guest)
            .Where(s => ids.Contains(s.BookingId)).OrderByDescending(s => s.CreatedAt)
            .ToListAsync()).ToLookup(s => s.BookingId);
        foreach (var booking in candidates)
        {
            try
            {
                var history = sessions[booking.Id];
                var current = history.FirstOrDefault();
                var document = GuestCheckInReminderActions.NeedsDocument(booking, guests[booking.Id]);
                var identity = !document && verification is not null && flags?.IsEnabled(FeatureFlags.CheckInIdentityVerification) == true
                    && current is { IsOpen: true } && current.CreatedAt < startOfToday && current.ExpiresAt >= now
                    && await GuestCheckInReminderActions.NeedsIdentityAsync(db, verification, current, CancellationToken.None);
                if (!document && !identity)
                    continue;

                handled.Add(booking.Id);
                // The follow-up can send at most once per day; outside it, use the existing one-reminder policy.
                if (history.Any(s => s.ReminderSentAt is { } reminder && (!FollowUpEnabled || reminder >= startOfToday))
                    || (document && current is { IsOpen: true } && current.CreatedAt >= startOfToday))
                    continue;

                var link = await checkInService.ResumeForReminderAsync(booking.Id, booking.OrgId, document, CancellationToken.None);
                if (link is not null)
                    await linkEmails.QueueAsync(link.SessionId, link.Token);
            }
            catch (Exception ex)
            {
                db.ChangeTracker.Clear();
                logger.LogError(ex, "Guest action reminder could not be queued for booking {BookingId}", booking.Id);
            }
        }

        return handled;
    }

    private async Task RemindAsync(DateTime today, DateTime now, HashSet<Guid> actionReminders, Guid[] orgIds)
    {
        var days = options.Value.ReminderDaysBefore;
        if (days <= 0)
            return;

        var firstDay = FollowUpEnabled ? today.AddDays(1) : today;
        var windowEnd = today.AddDays(FollowUpEnabled ? 2 : days);
        var startOfToday = RomeCalendar.StartOfDayUtc(today);
        var bookings = await db.Bookings
            .AsNoTracking()
            .Include(b => b.Property)
            .Include(b => b.Guest)
            .Where(b => orgIds.Contains(b.OrgId))
            .Where(b => b.Status == BookingStatus.Confirmed && b.NoShowAt == null && b.CheckInDate >= firstDay &&
                b.CheckInDate <= windowEnd)
            .ToListAsync();
        var flows = await FlowsOfAsync(bookings);
        bookings = bookings.Where(b => SendsLinks(flows, b.OrgId) && !actionReminders.Contains(b.Id)).ToList();
        if (bookings.Count == 0)
            return;

        var bookingIds = bookings.Select(b => b.Id).ToList();

        var notToRemind = await db.GuestCheckInSessions
            .Where(s =>
                bookingIds.Contains(s.BookingId) &&
                ((FollowUpEnabled ? s.ReminderSentAt >= startOfToday : s.ReminderSentAt != null) || CompletedStatuses.Contains(s.Status)))
            .Select(s => s.BookingId)
            .Distinct()
            .ToListAsync();

        var todayInRome = DateOnly.FromDateTime(today);
        var latestLinks = (await db.GuestCheckInSessions
                .Where(s => bookingIds.Contains(s.BookingId))
                .GroupBy(s => s.BookingId)
                .Select(g => new { BookingId = g.Key, CreatedAt = g.Max(s => s.CreatedAt) })
                .ToListAsync())
            .ToDictionary(l => l.BookingId, l => l.CreatedAt);
        notToRemind.AddRange(bookingIds.Where(id =>
            !latestLinks.TryGetValue(id, out var issuedAt) || RomeCalendar.DateInRome(issuedAt) >= todayInRome));

        var reported = await db.AlloggiatiWebReports
            .Where(r =>
                bookingIds.Contains(r.BookingId) &&
                (r.Status == AlloggiatiWebStatus.Inviato ||
                 r.Status == AlloggiatiWebStatus.InviatoManualmente))
            .Select(r => r.BookingId)
            .Distinct()
            .ToListAsync();

        var candidates = bookings.Where(b => !notToRemind.Contains(b.Id) && !reported.Contains(b.Id)).ToList();
        if (candidates.Count == 0)
            return;

        var withOperator = await VerificationHandOff.BookingsWithOperatorAsync(db, candidates.Select(b => b.Id).ToList(), CancellationToken.None);
        candidates = candidates.Where(b => !withOperator.Contains(b.Id)).ToList();
        if (candidates.Count == 0)
            return;

        // E23/F01/US01/T01: a stay with no e-mail address whose link the delivery service took over is not reminded: a new link would replace the one the guest already has
        // (in the chat of the portal), or the one the host is about to copy, and the reminder could reach nobody. Held by the service: the row is open and the link goes by a channel
        // of its own (the chat, the e-mail), or the row holds the token of a link that waits for the host (the one the host copies from its «To do», «Copia link»: the token is stored
        // only for a stay from a portal while a flag of the module is on, and cleared when the link is sent or the row ends). A row with no token (made with the flags off, or for
        // a stay that is not a portal's) has nothing to copy, and the stay is reminded as it always was.
        if (deliveries is not null)
        {
            var candidateIds = candidates.Select(b => b.Id).ToList();
            var heldByTheService = await db.CheckInLinkDeliveries
                .Where(d => candidateIds.Contains(d.BookingId) && d.EndedAt == null && (d.Channel != CheckInLinkChannel.Manual || d.LinkToken != null))
                .Select(d => d.BookingId)
                .ToListAsync();
            candidates = candidates
                .Where(b => !heldByTheService.Contains(b.Id) || !string.IsNullOrWhiteSpace(b.Guest?.Email))
                .ToList();
            if (candidates.Count == 0)
                return;
        }

        var guestsByBooking = await stayGuests.GetForBookingsAsync(candidates);
        foreach (var booking in candidates)
        {
            if (SwissGuestRecordRules.HasAllGuests(booking, guestsByBooking[booking.Id]))
                continue;

            try
            {
                var language = await db.GuestCheckInSessions
                    .Where(s => s.BookingId == booking.Id && s.Language != null)
                    .OrderByDescending(s => s.CreatedAt)
                    .Select(s => s.Language)
                    .FirstOrDefaultAsync();

                var link = FollowUpEnabled
                    ? await checkInService.ReissueLinkAsync(booking.Id, booking.OrgId)
                    : await checkInService.IssueLinkAsync(booking.Id, booking.OrgId);

                var session = await db.GuestCheckInSessions.SingleAsync(s => s.Id == link.SessionId);
                session.Language = language;
                session.ReminderSentAt = now;
                session.UpdatedAt = now;
                await db.SaveChangesAsync();

                var email = await linkEmails.QueueAsync(link.SessionId, link.Token);
                logger.LogInformation(
                    "Check-in reminder issued for booking {BookingId}, email {EmailStatus}", booking.Id, email.Status);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to issue the check-in reminder for booking {BookingId}", booking.Id);
            }
        }
    }
}
