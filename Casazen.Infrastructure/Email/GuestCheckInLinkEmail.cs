using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Exceptions;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Email;

/// <summary>
/// Email of a guest check-in link with its real outcome on the session (CO-09, A5-26): the host sees whether the email is
/// queued, handed to the provider or failed (and why), never "sent" when nothing left. Whatever the outcome the link stays
/// valid, so the host can copy it and send it another way.
/// </summary>
public interface IGuestCheckInLinkEmailQueue
{
    Task<GuestCheckInLinkEmailOutcome> QueueAsync(Guid sessionId, string token, CancellationToken cancellationToken = default);
}

public sealed record GuestCheckInLinkEmailOutcome(GuestCheckInLinkEmailStatus Status, string? Error = null);

public sealed class GuestCheckInLinkEmailQueue(
    AppDbContext db,
    IBackgroundJobClient backgroundJobClient,
    IOptions<EmailOptions> emailOptions,
    ILogger<GuestCheckInLinkEmailQueue> logger,
    TimeProvider? timeProvider = null) : IGuestCheckInLinkEmailQueue
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<GuestCheckInLinkEmailOutcome> QueueAsync(Guid sessionId, string token, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var session = await db.GuestCheckInSessions
            .Include(s => s.Booking)
                .ThenInclude(b => b.Guest)
            .FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken)
            ?? throw new NotFoundException($"Guest check-in session {sessionId} not found");

        var error = !emailOptions.Value.IsConfigured
            ? GuestCheckInLinkEmailErrors.ProviderNotConfigured
            : string.IsNullOrWhiteSpace(session.Booking.Guest?.Email)
                ? GuestCheckInLinkEmailErrors.NoRecipient
                : null;

        await SetAsync(session, error is null ? GuestCheckInLinkEmailStatus.Queued : GuestCheckInLinkEmailStatus.Failed, error, cancellationToken);
        if (error is not null)
        {
            logger.LogWarning(
                "Check-in link email of booking {BookingId} not queued: {Reason}", session.BookingId, error);
            return new GuestCheckInLinkEmailOutcome(GuestCheckInLinkEmailStatus.Failed, error);
        }

        try
        {
            var jobId = backgroundJobClient.Enqueue<GuestCheckInLinkEmailJob>(job => job.SendAsync(sessionId, token, 1));
            logger.LogInformation(
                "Check-in link email of booking {BookingId} queued (job {JobId})", session.BookingId, jobId);
            return new GuestCheckInLinkEmailOutcome(GuestCheckInLinkEmailStatus.Queued);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Check-in link email of booking {BookingId} could not be queued", session.BookingId);
            await SetAsync(session, GuestCheckInLinkEmailStatus.Failed, GuestCheckInLinkEmailErrors.QueueFailed, cancellationToken);
            return new GuestCheckInLinkEmailOutcome(GuestCheckInLinkEmailStatus.Failed, GuestCheckInLinkEmailErrors.QueueFailed);
        }
    }

    private async Task SetAsync(
        GuestCheckInSession session,
        GuestCheckInLinkEmailStatus status,
        string? error,
        CancellationToken cancellationToken)
    {
        session.LinkEmailStatus = status;
        session.LinkEmailError = error;
        session.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>
/// Hangfire job that sends the email of one check-in link and records the outcome on the session. The email is built when
/// it is sent (current guest address, template <see cref="EmailTemplates.GuestCheckInLink"/>, or
/// <see cref="EmailTemplates.GuestCheckInReminder"/> for the link the send job issued as the reminder of the missing data, in the
/// language of the session), and only while the link is still usable. Temporary provider errors are retried up to
/// <see cref="MaxAttempts"/> times; a refused email is not. With <c>Features:GuestPortal</c> on (E50/F01/US03/T01-T03) the e-mail of the link is
/// «Prepara il tuo arrivo» (<see cref="EmailTemplates.GuestPrepareArrival"/>: the stay link first, the check-in link second), in the language and with the
/// brand of the host, and goes in its name; the delivery tracking on the session is the same.
/// </summary>
public sealed class GuestCheckInLinkEmailJob(
    AppDbContext db,
    IEmailService emailService,
    PublicSiteLinks publicSiteLinks,
    IBackgroundJobClient backgroundJobClient,
    ILogger<GuestCheckInLinkEmailJob> logger,
    TimeProvider? timeProvider = null,
    AgencyDomainLinks? agencyLinks = null,
    IGuestEmailBrandingProvider? emailBranding = null,
    IGuestEmailLanguageProvider? emailLanguage = null,
    IGuestStayLinkProvider? stayLinks = null,
    IFeatureFlags? flags = null,
    IStayGuestService? stayGuests = null,
    IIdentityVerificationFlowService? verification = null,
    IConfiguration? configuration = null)
{
    public const int MaxAttempts = 4;

    public static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)];

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    // Provider errors are handled (and retried) here; Hangfire retries only unexpected errors (e.g. database), then drops
    // the job so the token does not stay in the Hangfire tables.
    [AutomaticRetry(Attempts = 3, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task SendAsync(Guid sessionId, string token, int attempt)
    {
        var session = await db.GuestCheckInSessions
            .Include(s => s.Booking)
                .ThenInclude(b => b.Guest)
            .Include(s => s.Booking)
                .ThenInclude(b => b.Property)
            .FirstOrDefaultAsync(s => s.Id == sessionId);
        if (session is null)
            return;

        var now = _clock.GetUtcNow().UtcDateTime;
        var booking = session.Booking;
        if (session.TokenHash != GuestCheckInService.HashToken(token) && session.IsOpen)
            return;
        var documentCorrection = false;
        var identityPending = false;
        if (session.IsOpen && session.ReminderSentAt is not null)
        {
            if (booking.NoShowAt is not null || session.LinkEmailStatus == GuestCheckInLinkEmailStatus.Sent
                || await StayLifecycleService.IsAlloggiatiSentAsync(db, booking.Id, CancellationToken.None))
                return;

            var records = stayGuests is null ? null : await stayGuests.GetForBookingAsync(booking);
            documentCorrection = records is not null && GuestCheckInReminderActions.NeedsDocument(booking, records);
            identityPending = !documentCorrection && verification is not null && flags?.IsEnabled(FeatureFlags.CheckInIdentityVerification) == true
                && await GuestCheckInReminderActions.NeedsIdentityAsync(db, verification, session, CancellationToken.None);

            if (!documentCorrection && !identityPending && flags?.IsEnabled(FeatureFlags.CheckInFollowUp) == true)
            {
                var remainingDays = (booking.CheckInDate.Date - _clock.TodayInRome()).Days;
                if (remainingDays is < 1 or > 2
                    || await VerificationHandOff.IsWithOperatorAsync(db, booking.Id, CancellationToken.None)
                    || (records is not null && SwissGuestRecordRules.HasAllGuests(booking, records)))
                    return;
            }
        }
        if (!session.IsOpen
            || session.ExpiresAt < now
            || session.TokenHash != GuestCheckInService.HashToken(token)
            || booking.Status is not (BookingStatus.Confirmed or BookingStatus.CheckedIn))
        {
            await FailAsync(session, GuestCheckInLinkEmailErrors.LinkNotUsable, now);
            return;
        }

        if (!await CommercialModuleAccess.HasAsync(db, session.OrgId, "identification", configuration))
        {
            await FailAsync(session, GuestCheckInLinkEmailErrors.LinkNotUsable, now);
            return;
        }

        if (!publicSiteLinks.IsConfigured)
        {
            await FailAsync(session, GuestCheckInLinkEmailErrors.LinkUnavailable, now);
            return;
        }

        var recipient = booking.Guest?.Email?.Trim();
        if (string.IsNullOrEmpty(recipient))
        {
            await FailAsync(session, GuestCheckInLinkEmailErrors.NoRecipient, now);
            return;
        }

        // NF-40: the email is in the language of the guest page (the choice saved on the session, Italian otherwise); a link issued as the
        // reminder of the missing data (ReminderSentAt set by the send job) carries the reminder text. E40/F01/US01/T03: the link is on the
        // agency's own domain when its guest area is served there (AgencyDomainLinks), on the CasaZen domain otherwise.
        var link = (await agencyLinks.ForOrgOrPlatformAsync(publicSiteLinks, booking.OrgId)).GuestCheckIn(token);
        var culture = await emailLanguage.CultureOrAsync(
            booking.OrgId,
            booking.Id,
            GuestLanguages.CultureOf(GuestLanguages.Resolve(session.Language, null)),
            session.Language);
        var branding = await emailBranding.ForOrgOrNullAsync(booking.OrgId);
        // E50/F01/US03/T03: with the guest portal on, «Prepara il tuo arrivo» takes the place of the e-mail of the check-in link (same job, same timing, same delivery tracking below; the reminder
        // of the missing data stays what it is): the stay link, made by the link service of the portal, is the main button and the check-in link of this session the second one. A booking that may
        // not have a stay link gets the e-mail it always got.
        var stayUrl = session.ReminderSentAt is null ? await stayLinks.UrlOrNullAsync(booking.OrgId, booking.Id) : null;
        var content = session.ReminderSentAt is null
            ? stayUrl is null
                ? EmailTemplates.GuestCheckInLink(
                    culture,
                    booking.Guest!.FirstName,
                    booking.Property.Name,
                    booking.CheckInDate,
                    link,
                    session.ExpiresAt,
                    branding)
                : EmailTemplates.GuestPrepareArrival(
                    culture,
                    booking.Guest!.FirstName,
                    booking.Property.Name,
                    booking.CheckInDate,
                    stayUrl,
                    link,
                    session.ExpiresAt,
                    branding)
            : EmailTemplates.GuestCheckInReminder(
                culture,
                booking.Guest!.FirstName,
                booking.Property.Name,
                booking.CheckInDate,
                link,
                session.ExpiresAt,
                branding,
                documentCorrection,
                identityPending);

        EmailSendResult result;
        try
        {
            result = content.FromName is null && content.ReplyTo is null
                ? await emailService.SendEmailAsync(recipient, content.Subject, content.HtmlBody)
                : await emailService.SendEmailAsync(recipient, content.Subject, content.HtmlBody, content.ReplyTo, content.FromName);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Check-in link email of booking {BookingId} failed on attempt {Attempt}", booking.Id, attempt);
            result = new EmailSendResult(false, ex.GetType().Name, IsTransient: true);
        }

        if (result.Success)
        {
            session.LinkEmailStatus = GuestCheckInLinkEmailStatus.Sent;
            session.LinkEmailError = null;
            if (flags?.IsEnabled(FeatureFlags.CheckInFollowUp) == true && session.ReminderSentAt is { } scheduled &&
                RomeCalendar.DateInRome(scheduled) == DateOnly.FromDateTime(booking.CheckInDate).AddDays(-2) &&
                RomeCalendar.DateInRome(now) == RomeCalendar.DateInRome(scheduled))
                booking.FirstCheckInReminderSentAt = now;
            session.SentAt = now;
            session.UpdatedAt = now;
            await db.SaveChangesAsync();
            logger.LogInformation("Check-in link email of booking {BookingId} handed to the provider", booking.Id);
            return;
        }

        if (result.Skipped)
        {
            await FailAsync(session, GuestCheckInLinkEmailErrors.ProviderNotConfigured, now);
            return;
        }

        if (result.IsTransient && attempt < MaxAttempts)
        {
            var delay = RetryDelays[Math.Min(attempt, RetryDelays.Length) - 1];
            backgroundJobClient.Schedule<GuestCheckInLinkEmailJob>(job => job.SendAsync(sessionId, token, attempt + 1), delay);
            logger.LogWarning(
                "Check-in link email of booking {BookingId} not delivered on attempt {Attempt}, retried in {Delay}: {Error}",
                booking.Id, attempt, delay, result.ErrorDetail);
            return;
        }

        logger.LogError(
            "Check-in link email of booking {BookingId} not delivered after {Attempt} attempts: {Error}",
            booking.Id, attempt, result.ErrorDetail);
        await FailAsync(
            session,
            result.IsTransient ? GuestCheckInLinkEmailErrors.NotDelivered : GuestCheckInLinkEmailErrors.Rejected,
            now);
    }

    private async Task FailAsync(GuestCheckInSession session, string error, DateTime now)
    {
        logger.LogWarning(
            "Check-in link email of booking {BookingId} not sent: {Reason}", session.BookingId, error);
        session.LinkEmailStatus = GuestCheckInLinkEmailStatus.Failed;
        session.LinkEmailError = error;
        session.UpdatedAt = now;
        await db.SaveChangesAsync();
    }
}
