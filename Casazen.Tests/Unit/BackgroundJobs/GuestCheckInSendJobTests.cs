using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Options;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Email;
using Casazen.Web.BackgroundJobs;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.BackgroundJobs;

public class GuestCheckInSendJobTests
{
    [Fact]
    public async Task ExecuteAsync_OrgFlowManual_IssuesNoLink()
    {
        await using var db = CreateContext();
        var booking = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, daysUntilCheckIn: 1);
        db.BookingFlowSettings.Add(new BookingFlowSettings { OrgId = booking.OrgId, CheckInLinkMode = BookingFlowMode.Manual, CheckInLinkDaysBefore = 3 });
        await db.SaveChangesAsync();
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()));

        await harness.RunSendJobAsync(withFlow: true);

        Assert.False(await db.GuestCheckInSessions.AnyAsync(s => s.BookingId == booking.Id));
        Assert.Empty(harness.QueuedJobs);
    }

    [Fact]
    public async Task ExecuteAsync_OrgFlowFiveDaysBefore_IssuesLinksWithinTheOrgWindowOnly()
    {
        await using var db = CreateContext();
        var withinOrgWindow = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, daysUntilCheckIn: 5);
        var beyondOrgWindow = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, daysUntilCheckIn: 6);
        db.BookingFlowSettings.Add(new BookingFlowSettings { OrgId = withinOrgWindow.OrgId, CheckInLinkMode = BookingFlowMode.Automatic, CheckInLinkDaysBefore = 5 });
        db.BookingFlowSettings.Add(new BookingFlowSettings { OrgId = beyondOrgWindow.OrgId, CheckInLinkMode = BookingFlowMode.Automatic, CheckInLinkDaysBefore = 5 });
        await db.SaveChangesAsync();
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()));

        await harness.RunSendJobAsync(withFlow: true);

        Assert.True(await db.GuestCheckInSessions.AnyAsync(s => s.BookingId == withinOrgWindow.Id));
        Assert.False(await db.GuestCheckInSessions.AnyAsync(s => s.BookingId == beyondOrgWindow.Id));
    }

    [Fact]
    public async Task ExecuteAsync_OrgWithoutFlow_SendsWithTheDefaultWindow()
    {
        await using var db = CreateContext();
        var lastDay = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, daysUntilCheckIn: 3);
        var beyond = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, daysUntilCheckIn: 4);
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()));

        await harness.RunSendJobAsync(withFlow: true);

        Assert.True(await db.GuestCheckInSessions.AnyAsync(s => s.BookingId == lastDay.Id));
        Assert.False(await db.GuestCheckInSessions.AnyAsync(s => s.BookingId == beyond.Id));
    }

    [Fact]
    public async Task ExecuteAsync_EmailRejected_KeepsLinkOpenWithFailedEmailAndIssuesNoSecondLink()
    {
        await using var db = CreateContext();
        var booking = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, daysUntilCheckIn: 1);
        var harness = new Harness(db, EmailResult(new EmailSendResult(false, "invalid address")));

        await harness.RunSendJobAsync();
        await harness.RunQueuedEmailJobsAsync();
        await harness.RunSendJobAsync();

        var session = Assert.Single(await db.GuestCheckInSessions.Where(s => s.BookingId == booking.Id).ToListAsync());
        Assert.Equal(GuestCheckInSessionStatus.Inviato, session.Status);
        Assert.Equal(GuestCheckInLinkEmailStatus.Failed, session.LinkEmailStatus);
        Assert.Equal(GuestCheckInLinkEmailErrors.Rejected, session.LinkEmailError);
        Assert.Null(session.SentAt);
        harness.Email.Verify(s => s.SendEmailAsync(booking.Guest.Email, It.IsAny<string>(), It.IsAny<string>()), Times.Once);
    }

    [Theory]
    [InlineData("2026-09-24T12:00:00Z")]
    [InlineData("2026-09-24T23:30:00Z")]
    public async Task ExecuteAsync_ArrivalOnLastDayOfWindow_IssuesLinkAtAnyHourUtc(string utcNow)
    {
        var clock = new FixedTimeProvider(DateTimeOffset.Parse(utcNow, CultureInfo.InvariantCulture));
        await using var db = CreateContext();
        var lastDay = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, daysUntilCheckIn: 3, clock.TodayInRome());
        var beyond = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, daysUntilCheckIn: 4, clock.TodayInRome());
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()), clock: clock);

        await harness.RunSendJobAsync();

        Assert.True(await db.GuestCheckInSessions.AnyAsync(s => s.BookingId == lastDay.Id));
        Assert.False(await db.GuestCheckInSessions.AnyAsync(s => s.BookingId == beyond.Id));
    }

    [Fact]
    public async Task ExecuteAsync_CheckedInBookingWithoutSession_SendsGuestLinkAndRecordsSent()
    {
        await using var db = CreateContext();
        var (bookingId, _) = await SeedBookingAsync(db, BookingStatus.CheckedIn);
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()));

        await harness.RunSendJobAsync();
        var session = await db.GuestCheckInSessions.SingleAsync(s => s.BookingId == bookingId);
        Assert.Equal(GuestCheckInLinkEmailStatus.Queued, session.LinkEmailStatus);
        await harness.RunQueuedEmailJobsAsync();

        var (to, subject, html) = Assert.Single(harness.SentEmails);
        Assert.Equal("anna@example.com", to);
        Assert.Contains("Completa il check-in", subject);
        Assert.Matches("https://public\\.example/checkin/[0-9a-f]{64}", html);
        Assert.Contains("Il link è valido fino al", html);
        await db.Entry(session).ReloadAsync();
        Assert.Equal(GuestCheckInLinkEmailStatus.Sent, session.LinkEmailStatus);
        Assert.NotNull(session.SentAt);
        Assert.Equal(TimeSpan.FromDays(7), session.ExpiresAt - session.CreatedAt);
    }

    [Fact]
    public async Task ExecuteAsync_SessionLifetimeConfigured_LinkExpiresAfterConfiguredDays()
    {
        await using var db = CreateContext();
        var (bookingId, _) = await SeedBookingAsync(db, BookingStatus.Confirmed);
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()), sessionLifetimeDays: 2);

        await harness.RunSendJobAsync();

        var session = await db.GuestCheckInSessions.SingleAsync(s => s.BookingId == bookingId);
        Assert.Equal(TimeSpan.FromDays(2), session.ExpiresAt - session.CreatedAt);
    }

    [Fact]
    public async Task ExecuteAsync_LinkExpiredByTime_MarksItExpiredAndIssuesANewLink()
    {
        await using var db = CreateContext();
        var (bookingId, orgId) = await SeedBookingAsync(db, BookingStatus.CheckedIn);
        var stale = new GuestCheckInSession
        {
            BookingId = bookingId,
            OrgId = orgId,
            TokenHash = GuestCheckInService.HashToken("old-token"),
            Status = GuestCheckInSessionStatus.InCompilazione,
            CreatedAt = DateTime.UtcNow.AddDays(-8),
            ExpiresAt = DateTime.UtcNow.AddDays(-1),
        };
        db.GuestCheckInSessions.Add(stale);
        await db.SaveChangesAsync();
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()));

        await harness.RunSendJobAsync();

        var sessions = await db.GuestCheckInSessions.Where(s => s.BookingId == bookingId).OrderBy(s => s.CreatedAt).ToListAsync();
        Assert.Equal(2, sessions.Count);
        Assert.Equal(GuestCheckInSessionStatus.Scaduto, sessions[0].Status);
        Assert.Equal(GuestCheckInSessionStatus.Inviato, sessions[1].Status);
        Assert.True(sessions[1].ExpiresAt > DateTime.UtcNow);
        Assert.Single(harness.QueuedJobs);
    }

    [Fact]
    public async Task ExecuteAsync_CheckedInBookingWithReportDeclaredSent_DoesNotIssueLink()
    {
        await using var db = CreateContext();
        var (bookingId, _) = await SeedBookingAsync(db, BookingStatus.CheckedIn);
        db.AlloggiatiWebReports.Add(new AlloggiatiWebReport
        {
            BookingId = bookingId,
            GuestId = db.Bookings.Single(b => b.Id == bookingId).GuestId,
            Status = AlloggiatiWebStatus.InviatoManualmente,
            ReportedAt = TimeProvider.System.TodayInRome(),
        });
        await db.SaveChangesAsync();
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()));

        await harness.RunSendJobAsync();

        Assert.Empty(await db.GuestCheckInSessions.ToListAsync());
        Assert.Empty(harness.QueuedJobs);
    }

    [Fact]
    public async Task ExecuteAsync_GuestDataCompletedByHost_DoesNotIssueLink()
    {
        await using var db = CreateContext();
        var (bookingId, orgId) = await SeedBookingAsync(db, BookingStatus.Confirmed);
        db.StayGuests.Add(CompleteSingleGuest(bookingId, orgId));
        await db.SaveChangesAsync();
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()));

        await harness.RunSendJobAsync();

        Assert.Empty(await db.GuestCheckInSessions.ToListAsync());
        Assert.Empty(harness.QueuedJobs);
    }

    [Fact]
    public async Task ExecuteAsync_PublicSiteBaseUrlMissing_CreatesNoSessionAndQueuesNothing()
    {
        await using var db = CreateContext();
        await SeedBookingAsync(db, BookingStatus.Confirmed);
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()), publicSiteBaseUrl: null);

        await harness.RunSendJobAsync();

        Assert.Empty(await db.GuestCheckInSessions.ToListAsync());
        Assert.Empty(harness.QueuedJobs);
    }

    [Fact]
    public async Task ExecuteAsync_GuestNameWithMarkup_IsHtmlEncodedInEmail()
    {
        await using var db = CreateContext();
        var (bookingId, _) = await SeedBookingAsync(db, BookingStatus.CheckedIn);
        var guest = db.Bookings.Include(b => b.Guest).Single(b => b.Id == bookingId).Guest;
        guest.FirstName = "<a href=\"https://phish.example\">Paga qui</a>";
        await db.SaveChangesAsync();
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()));

        await harness.RunSendJobAsync();
        await harness.RunQueuedEmailJobsAsync();

        var (_, _, html) = Assert.Single(harness.SentEmails);
        Assert.DoesNotContain("<a href=\"https://phish.example\"", html);
        Assert.Contains("&lt;a href=&quot;https://phish.example&quot;&gt;Paga qui&lt;/a&gt;", html);
    }

    [Fact]
    public async Task SendAsync_TransientFailure_SchedulesRetryThenFailsAfterLastAttempt()
    {
        await using var db = CreateContext();
        await SeedBookingAsync(db, BookingStatus.Confirmed);
        var harness = new Harness(db, EmailResult(new EmailSendResult(false, "503", IsTransient: true)));
        await harness.RunSendJobAsync();
        var (sessionId, token, _) = Assert.Single(harness.QueuedJobs);

        await harness.EmailJob().SendAsync(sessionId, token, 1);

        var retry = Assert.Single(harness.ScheduledJobs);
        Assert.Equal(2, retry.Attempt);
        var session = await db.GuestCheckInSessions.SingleAsync();
        Assert.Equal(GuestCheckInLinkEmailStatus.Queued, session.LinkEmailStatus);

        await harness.EmailJob().SendAsync(sessionId, token, GuestCheckInLinkEmailJob.MaxAttempts);

        await db.Entry(session).ReloadAsync();
        Assert.Equal(GuestCheckInLinkEmailStatus.Failed, session.LinkEmailStatus);
        Assert.Equal(GuestCheckInLinkEmailErrors.NotDelivered, session.LinkEmailError);
        Assert.Single(harness.ScheduledJobs);
    }

    [Fact]
    public async Task SendAsync_LinkReplacedBeforeTheEmailLeft_SendsNothing()
    {
        await using var db = CreateContext();
        var (bookingId, orgId) = await SeedBookingAsync(db, BookingStatus.Confirmed);
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()));
        await harness.RunSendJobAsync();
        var (sessionId, token, _) = Assert.Single(harness.QueuedJobs);
        await harness.CheckIn.IssueLinkAsync(bookingId, orgId);

        await harness.EmailJob().SendAsync(sessionId, token, 1);

        Assert.Empty(harness.SentEmails);
        var replaced = await db.GuestCheckInSessions.SingleAsync(s => s.Id == sessionId);
        Assert.Equal(GuestCheckInSessionStatus.Scaduto, replaced.Status);
        Assert.Equal(GuestCheckInLinkEmailErrors.LinkNotUsable, replaced.LinkEmailError);
    }

    [Fact]
    public async Task QueueAsync_GuestWithoutEmail_RecordsFailedWithoutQueueing()
    {
        await using var db = CreateContext();
        var (bookingId, orgId) = await SeedBookingAsync(db, BookingStatus.Confirmed);
        db.Bookings.Include(b => b.Guest).Single(b => b.Id == bookingId).Guest.Email = " ";
        await db.SaveChangesAsync();
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()));
        var link = await harness.CheckIn.IssueLinkAsync(bookingId, orgId);

        var outcome = await harness.Queue().QueueAsync(link.SessionId, link.Token);

        Assert.Equal(new GuestCheckInLinkEmailOutcome(GuestCheckInLinkEmailStatus.Failed, GuestCheckInLinkEmailErrors.NoRecipient), outcome);
        Assert.Empty(harness.QueuedJobs);
        var session = await db.GuestCheckInSessions.SingleAsync();
        Assert.Equal(GuestCheckInLinkEmailStatus.Failed, session.LinkEmailStatus);
        Assert.Equal(GuestCheckInSessionStatus.Inviato, session.Status);
    }

    [Fact]
    public async Task InvalidSavedDocumentReopensCheckInAndEmailsOnlyTheGuest()
    {
        await using var db = CreateContext();
        var clock = ClockAtEightUtc(0);
        var booking = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, 1, clock.TodayInRome());
        var record = CompleteSingleGuest(booking.Id, booking.OrgId);
        record.DocumentNumber = "INVALID";
        db.StayGuests.Add(record);
        var original = EarlierLink(booking, clock, "it");
        original.Status = GuestCheckInSessionStatus.Completo;
        original.CompletedAt = original.CreatedAt;
        db.GuestCheckInSessions.Add(original);
        await db.SaveChangesAsync();
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()), clock: clock);

        await harness.RunSendJobAsync(followUp: true);
        await harness.RunSendJobAsync(followUp: true);
        await harness.RunQueuedEmailJobsAsync(followUp: true);

        var link = Assert.Single(harness.QueuedJobs);
        var email = Assert.Single(harness.SentEmails);
        Assert.Equal(booking.Guest.Email, email.To);
        Assert.Contains("correggi il numero del documento", email.Html);
        Assert.DoesNotContain("INVALID", email.Html);
        Assert.Equal(original.Id, link.SessionId);
        Assert.Null(await harness.CheckIn.GetPublicViewAsync("earlier-link-" + booking.Id));
        var view = Assert.IsType<GuestCheckInPublicView>(await harness.CheckIn.GetPublicViewAsync(link.Token));
        Assert.False(view.IsCompleted);
        Assert.True(view.DocumentCorrectionNeeded);
    }

    [Fact]
    public async Task IdentityReminderKeepsTheProgressOfTheExistingSession()
    {
        await using var db = CreateContext();
        var clock = ClockAtEightUtc(0);
        var booking = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, 1, clock.TodayInRome());
        db.StayGuests.Add(CompleteSingleGuest(booking.Id, booking.OrgId));
        var original = EarlierLink(booking, clock, "it");
        original.Status = GuestCheckInSessionStatus.InCompilazione;
        original.BiometricConsentAt = original.CreatedAt;
        original.BiometricAttempts = 1;
        db.GuestCheckInSessions.Add(original);
        await db.SaveChangesAsync();

        var verification = new Mock<IIdentityVerificationFlowService>();
        verification.Setup(s => s.GetStateAsync(It.IsAny<GuestCheckInSession>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IdentityVerificationState(IdentityVerificationSteps.Selfie, null,
                true, true, false, true, 2, false, false, 0));
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()), clock: clock, verification: verification.Object);

        await harness.RunSendJobAsync(followUp: true);
        await harness.RunQueuedEmailJobsAsync(followUp: true);

        Assert.Contains("completa la verifica", Assert.Single(harness.SentEmails).Html);
        Assert.Equal(original.Id, Assert.Single(harness.QueuedJobs).SessionId);
        var kept = await db.GuestCheckInSessions.SingleAsync();
        Assert.Equal(original.CreatedAt, kept.BiometricConsentAt);
        Assert.Equal(1, kept.BiometricAttempts);
    }

    [Fact]
    public async Task GuestCheckInReminder_OneReminderPerStay_Test()
    {
        var day = ClockAtEightUtc(daysFromToday: 0);
        await using var db = CreateContext();
        var booking = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, daysUntilCheckIn: 1, day.TodayInRome());
        db.GuestCheckInSessions.Add(EarlierLink(booking, day, language: "de"));
        await db.SaveChangesAsync();

        var today = new Harness(db, EmailResult(EmailSendResult.Sent()), clock: day);
        await today.RunSendJobAsync();
        await today.RunSendJobAsync();
        var tomorrow = new Harness(db, EmailResult(EmailSendResult.Sent()), clock: ClockAtEightUtc(daysFromToday: 1));
        await tomorrow.RunSendJobAsync();

        var reminder = Assert.Single(await db.GuestCheckInSessions
            .Where(s => s.BookingId == booking.Id && s.ReminderSentAt != null)
            .ToListAsync());
        Assert.Equal("de", reminder.Language);
        Assert.Single(today.QueuedJobs);
        Assert.Empty(tomorrow.QueuedJobs);

        await today.RunQueuedEmailJobsAsync();
        var (_, subject, _) = Assert.Single(today.SentEmails);
        Assert.StartsWith("Erinnerung", subject, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManualRelease_RequiresCompleteRecordsAndScope_ThenReleasesOnceWithoutGuestEmail()
    {
        await using var db = CreateContext();
        var booking = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, 2);
        booking.Guest.Email = string.Empty;
        db.PropertyAccessCodes.Add(new PropertyAccessCode { OrgId = booking.OrgId, PropertyId = booking.PropertyId, EncryptedCode = "example" });
        await db.SaveChangesAsync();
        var guest = CompleteSingleGuest(booking.Id, booking.OrgId);
        var wizard = new Mock<ICheckInWizardService>();
        CheckInState State(StayGuest[] guests) => new(null!, default, guests, [], [], null, null!, null!, null!, null!, "");
        wizard.Setup(w => w.GetStateAsync(booking.Id, default)).ReturnsAsync(State([]));
        var events = new Mock<IDomainEventRecorder>();
        var codes = new AccessCodeService(db, NullLogger<AccessCodeService>.Instance);
        var service = new ManualCheckInRelease(db, Mock.Of<IStayGuestService>(), codes,
            wizard.Object, events.Object, new Services.TestFeatureFlags(FeatureFlags.CheckInFollowUp, FeatureFlags.CheckInIdentityVerification),
            TimeProvider.System, Mock.Of<IEmailQueue>());
        var scope = new HostScope(booking.OrgId);
        Assert.Equal("not_found", await service.ConfirmAsync(new HostScope(Guid.NewGuid()), booking.Id, "operator", default));
        Assert.Equal("guest_data", await service.ConfirmAsync(scope, booking.Id, "operator", default));
        Assert.Empty(db.BiometricVerificationLogs);
        Assert.Null(await codes.GetAccessCodeAsync(booking.Id, "operator", scope));
        wizard.Setup(w => w.GetStateAsync(booking.Id, default)).ReturnsAsync(State([guest]));
        Assert.Equal("accepted", await service.ConfirmAsync(scope, booking.Id, "operator", default));
        Assert.Equal("accepted", await service.ConfirmAsync(scope, booking.Id, "operator", default));
        Assert.Equal("example", await codes.GetAccessCodeAsync(booking.Id, "operator", scope));
        Assert.True((await db.GuestCheckInSessions.SingleAsync()).IsCompleted);
        Assert.Equal("operator", (await db.BiometricVerificationLogs.SingleAsync()).OperatorUserId);
        Assert.Equal(AccessCodeReleaseChannels.Operator, (await db.AccessCodeReleaseLogs.SingleAsync()).Channel);
        events.Verify(e => e.Record(DomainEventType.ManualCheckInRelease, booking.Id, It.IsAny<object>(),
            It.IsAny<string>(), booking.OrgId), Times.Once);
    }

    [Fact]
    public async Task FollowUp_RemindsOnEachPreArrivalDayAndPreservesTheSession()
    {
        var day = ClockAtEightUtc(0);
        await using var db = CreateContext();
        var booking = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, 2, day.TodayInRome());
        var existing = EarlierLink(booking, day, "de");
        db.GuestCheckInSessions.Add(existing);
        await db.SaveChangesAsync();

        for (var offset = 0; offset <= 2; offset++)
        {
            var run = new Harness(db, EmailResult(EmailSendResult.Sent()), clock: ClockAtEightUtc(offset));
            await run.RunSendJobAsync(followUp: true);
            await run.RunSendJobAsync(followUp: true);
            Assert.Equal(offset < 2 ? 1 : 0, run.QueuedJobs.Count);
            if (offset == 0) Assert.Null(booking.FirstCheckInReminderSentAt);
            await run.RunQueuedEmailJobsAsync(followUp: true);
            Assert.Equal(day.GetUtcNow().UtcDateTime, (await db.Bookings.SingleAsync()).FirstCheckInReminderSentAt);
        }
        Assert.Equal(existing.Id, (await db.GuestCheckInSessions.SingleAsync()).Id);
    }

    [Fact]
    public async Task GuestCheckInReminder_OnlyBookerContact_NoMarketing_Test()
    {
        var day = ClockAtEightUtc(daysFromToday: 0);
        await using var db = CreateContext();
        var booking = await SeedBookingEntityAsync(db, BookingStatus.Confirmed, daysUntilCheckIn: 1, day.TodayInRome());
        db.GuestCheckInSessions.Add(EarlierLink(booking, day, language: null));
        db.MarketingConsentRecords.Add(new MarketingConsentRecord
        {
            OrgId = booking.OrgId,
            BookingId = booking.Id,
            GuestId = booking.GuestId,
            MarketingEmail = "anna.offerte@example.com",
            ConsentEmail = true,
            EmailConfirmed = true,
            ConsentTextVersion = "v1",
        });
        await db.SaveChangesAsync();
        var harness = new Harness(db, EmailResult(EmailSendResult.Sent()), clock: day);

        await harness.RunSendJobAsync();
        await harness.RunQueuedEmailJobsAsync();

        var (to, subject, html) = Assert.Single(harness.SentEmails);
        Assert.Equal("anna@example.com", to);
        Assert.StartsWith("Promemoria", subject, StringComparison.Ordinal);
        harness.Email.Verify(
            s => s.SendEmailAsync("anna.offerte@example.com", It.IsAny<string>(), It.IsAny<string>()),
            Times.Never);
        var links = System.Text.RegularExpressions.Regex.Matches(html, "href=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        var link = Assert.Single(links, url => !url.Contains('?'));
        Assert.Matches("^https://public\\.example/checkin/[0-9a-f]{64}$", link);
        Assert.Equal(new[] { link, link + "?invoice=1" }, links);
        Assert.DoesNotContain("unsubscribe", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("disiscri", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("newsletter", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("offert", html, StringComparison.OrdinalIgnoreCase);
    }

    private static FixedTimeProvider ClockAtEightUtc(int daysFromToday) =>
        new(new DateTimeOffset(TimeProvider.System.TodayInRome().AddDays(daysFromToday).AddHours(8), TimeSpan.Zero));

    private static GuestCheckInSession EarlierLink(Booking booking, TimeProvider clock, string? language)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return new GuestCheckInSession
        {
            BookingId = booking.Id,
            OrgId = booking.OrgId,
            TokenHash = GuestCheckInService.HashToken("earlier-link-" + booking.Id),
            Status = GuestCheckInSessionStatus.Inviato,
            Language = language,
            CreatedAt = now.AddDays(-2),
            UpdatedAt = now.AddDays(-2),
            ExpiresAt = now.AddDays(5),
        };
    }

    private static EmailSendResult EmailResult(EmailSendResult result) => result;

    private static StayGuest CompleteSingleGuest(Guid bookingId, Guid orgId) => new()
    {
        BookingId = bookingId,
        OrgId = orgId,
        Position = 0,
        Type = StayGuestType.SingleGuest,
        FirstName = "Anna",
        LastName = "Bianchi",
        Gender = Gender.Female,
        DateOfBirth = new DateTime(1990, 5, 1, 0, 0, 0, DateTimeKind.Utc),
        BornInItaly = true,
        BirthComuneName = "Roma",
        BirthProvince = "RM",
        CitizenshipName = "Italia",
        DocumentType = GuestDocumentType.IdentityCard,
        DocumentNumber = "CA12345AB",
        DocumentIssuePlaceName = "Roma",
        DataSource = StayGuestDataSource.Host,
        EnteredByUserId = "auth0|owner",
    };

    private sealed class Harness
    {
        private readonly AppDbContext _db;
        private readonly Mock<IBackgroundJobClient> _jobs = new();
        private readonly string? _publicSiteBaseUrl;
        private readonly IOptions<GuestCheckInOptions> _options;
        private readonly TimeProvider _clock;
        private readonly IIdentityVerificationFlowService? _verification;

        public Harness(
            AppDbContext db,
            EmailSendResult emailResult,
            string? publicSiteBaseUrl = "https://public.example",
            int sessionLifetimeDays = 7,
            TimeProvider? clock = null,
            IIdentityVerificationFlowService? verification = null)
        {
            _db = db;
            _verification = verification;
            _clock = clock ?? TimeProvider.System;
            _publicSiteBaseUrl = publicSiteBaseUrl;
            _options = Options.Create(new GuestCheckInOptions { SendWindowDays = 3, SessionLifetimeDays = sessionLifetimeDays });
            Email
                .Setup(s => s.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Callback<string, string, string>((to, subject, html) =>
                {
                    if (emailResult.Success)
                        SentEmails.Add((to, subject, html));
                })
                .ReturnsAsync(emailResult);
            _jobs
                .Setup(c => c.Create(It.IsAny<Job>(), It.IsAny<IState>()))
                .Returns((Job job, IState state) =>
                {
                    var call = ((Guid)job.Args[0], (string)job.Args[1], (int)job.Args[2]);
                    if (state is ScheduledState)
                        ScheduledJobs.Add(new ScheduledCall(call.Item1, call.Item3));
                    else
                        QueuedJobs.Add(call);
                    return Guid.NewGuid().ToString();
                });
            CheckIn = new GuestCheckInService(db, NullLogger<GuestCheckInService>.Instance, options: _options, timeProvider: _clock, configuration: CommercialTestWorkspace.Configuration);
        }

        public Mock<IEmailService> Email { get; } = new();
        public GuestCheckInService CheckIn { get; }
        public List<(string To, string Subject, string Html)> SentEmails { get; } = [];
        public List<(Guid SessionId, string Token, int Attempt)> QueuedJobs { get; } = [];
        public List<ScheduledCall> ScheduledJobs { get; } = [];

        public GuestCheckInLinkEmailQueue Queue() =>
            new(_db, _jobs.Object, EmailTestHelpers.ConfiguredEmail(), NullLogger<GuestCheckInLinkEmailQueue>.Instance);

        private IStayGuestService StayGuests() =>
            new StayGuestService(_db, new AlloggiatiCodeTableService(_db, NullLogger<AlloggiatiCodeTableService>.Instance));

        private Services.TestFeatureFlags Flags(bool followUp) =>
            new((followUp ? new[] { FeatureFlags.CheckInFollowUp } : Array.Empty<string>())
                .Concat(_verification is null ? [] : new[] { FeatureFlags.CheckInIdentityVerification }).ToArray());

        public GuestCheckInLinkEmailJob EmailJob(bool followUp = false) =>
            new(_db, Email.Object, EmailTestHelpers.Links(_publicSiteBaseUrl), _jobs.Object, NullLogger<GuestCheckInLinkEmailJob>.Instance, _clock,
                flags: Flags(followUp), stayGuests: StayGuests(), verification: _verification, configuration: CommercialTestWorkspace.Configuration);

        public Task RunSendJobAsync(bool withFlow = false, bool followUp = false) =>
            new GuestCheckInSendJob(
                _db,
                CheckIn,
                Queue(),
                new StayGuestService(_db, new AlloggiatiCodeTableService(_db, NullLogger<AlloggiatiCodeTableService>.Instance)),
                EmailTestHelpers.Links(_publicSiteBaseUrl),
                _options,
                Mock.Of<ILogger<GuestCheckInSendJob>>(),
                _clock,
                flowSettings: withFlow
                    ? new BookingFlowSettingsService(_db, _options, _clock, NullLogger<BookingFlowSettingsService>.Instance)
                    : null,
                flags: Flags(followUp),
                verification: _verification, configuration: CommercialTestWorkspace.Configuration).ExecuteAsync();

        public async Task RunQueuedEmailJobsAsync(bool followUp = false)
        {
            foreach (var (sessionId, token, attempt) in QueuedJobs.ToList())
                await EmailJob(followUp).SendAsync(sessionId, token, attempt);
        }
    }

    private sealed record ScheduledCall(Guid SessionId, int Attempt);

    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options, null, TestDataProtection.Shared);
    }

    private static async Task<(Guid BookingId, Guid OrgId)> SeedBookingAsync(
        AppDbContext context,
        BookingStatus status)
    {
        var booking = await SeedBookingEntityAsync(context, status, daysUntilCheckIn: 0);
        return (booking.Id, booking.OrgId);
    }

    private static async Task<Booking> SeedBookingEntityAsync(
        AppDbContext context,
        BookingStatus status,
        int daysUntilCheckIn,
        DateTime? today = null)
    {
        var romeToday = today ?? TimeProvider.System.TodayInRome();
        var orgId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        var guestId = Guid.NewGuid();
        var bookingId = Guid.NewGuid();

        var org = new OrgEntity
        {
            Id = orgId,
            Name = "Test Org",
            Slug = $"org-{orgId:N}",
            DisplayName = "Test Org",
            ContactEmail = "host@example.com",
        };

        var property = new Property
        {
            Id = propertyId,
            OrgId = orgId,
            OwnerId = "auth0|owner",
            Name = "Casa Test",
            Address = "Via Test 1",
            City = "Roma",
            PostalCode = "00100",
            NightlyRate = 100m,
            MaxGuests = 4,
        };

        var guest = new Guest
        {
            Id = guestId,
            OrgId = orgId,
            FirstName = "Anna",
            LastName = "Bianchi",
            Email = "anna@example.com",
        };

        var booking = new Booking
        {
            Id = bookingId,
            PropertyId = propertyId,
            OrgId = orgId,
            GuestId = guestId,
            Guest = guest,
            Property = property,
            Org = org,
            CheckInDate = romeToday.AddDays(daysUntilCheckIn),
            CheckOutDate = romeToday.AddDays(daysUntilCheckIn + 2),
            Status = status,
            Source = BookingSource.Direct,
            NumberOfGuests = 1,
            TotalPrice = 100m,
        };

        context.Orgs.Add(CommercialTestWorkspace.Activate(org, "identification"));
        context.Properties.Add(property);
        context.Guests.Add(guest);
        context.Bookings.Add(booking);

        await context.SaveChangesAsync();
        return booking;
    }
}
