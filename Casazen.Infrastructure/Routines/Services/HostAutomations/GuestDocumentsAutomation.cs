using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Operations.Contracts;
using Casazen.Core.Regulatory;
using Casazen.Core.Routines.Contracts;
using Casazen.Core.Routines.Entities;
using Casazen.Core.Routines.Enums;
using Casazen.Core.Routines.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.CheckIn.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Routines.Services.HostAutomations;

public sealed class GuestDocumentsAutomation(
    AppDbContext db,
    IGuestCheckInService checkIn,
    IGuestCheckInLinkEmailQueue emails,
    IStayGuestService stayGuests,
    IStayJourneyService journeys,
    IConfiguration configuration,
    TimeProvider clock) : IHostAutomationWork
{
    public HostAutomationKind Kind => HostAutomationKind.GuestDocuments;

    public bool OnlyInWritingHours => true;

    public async Task<IReadOnlyList<AutomationSubject>> DueAsync(HostAutomation settings, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var stays = await StayAutomationReader.Upcoming(db, settings, now).ToListAsync(ct);
        return stays.Where(b => StayAutomationReader.IsDue(b, settings, now)).Select(b => StayAutomationReader.SubjectOf(b, "documents")).ToList();
    }

    public async Task<AutomationSubject?> SubjectAsync(Guid orgId, Guid subjectId, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking().Include(b => b.Property).FirstOrDefaultAsync(b => b.Id == subjectId && b.OrgId == orgId, ct);
        return booking is null ? null : StayAutomationReader.SubjectOf(booking, "documents");
    }

    public async Task<AutomationCheck> CheckAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking().Include(b => b.Guest).Include(b => b.Property)
            .FirstAsync(b => b.Id == subject.Id && b.OrgId == settings.OrgId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        if (booking.Status is not (BookingStatus.Confirmed or BookingStatus.CheckedIn) || booking.NoShowAt is not null
            || DateOnly.FromDateTime(booking.CheckOutDate) < HostAutomationRules.LocalDay(now, booking.Property.Timezone)
            || !await CommercialModuleAccess.HasAsync(db, settings.OrgId, "identification", configuration, ct))
            return new AutomationCheck(false, HostAutomationCodes.NotApplicable);
        if (await GuestDocumentsState.AreSentAsync(db, settings.OrgId, booking.Id, ct)
            || SwissGuestRecordRules.HasAllGuests(booking, await stayGuests.GetForBookingAsync(booking, ct)))
            return new AutomationCheck(false, HostAutomationCodes.DocumentsComplete);
        if (await WroteTodayAsync(booking, ct))
            return new AutomationCheck(false, HostAutomationCodes.AlreadyReminded);
        return string.IsNullOrWhiteSpace(booking.Guest?.Email)
            ? new AutomationCheck(false, HostAutomationCodes.NoEmail)
            : new AutomationCheck(true, HostAutomationCodes.WouldSend);
    }

    public Task<AutomationResult> PrepareAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct) =>
        Task.FromResult(new AutomationResult(HostAutomationOutcome.Prepared, HostAutomationCodes.Prepared, Recommended: true));

    public async Task<AutomationResult> ActAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct)
    {
        var hasSession = await db.GuestCheckInSessions.AnyAsync(s => s.BookingId == subject.Id && s.OrgId == settings.OrgId, ct);
        var link = hasSession
            ? await checkIn.ResumeForReminderAsync(subject.Id, settings.OrgId, documentCorrection: false, ct)
            : await checkIn.IssueLinkAsync(subject.Id, settings.OrgId);
        if (link is null)
            return new AutomationResult(HostAutomationOutcome.Skipped, HostAutomationCodes.AlreadyReminded, Retry: true);

        var email = await emails.QueueAsync(link.SessionId, link.Token, ct);
        if (email.Status == GuestCheckInLinkEmailStatus.Failed)
            return new AutomationResult(HostAutomationOutcome.Failed, HostAutomationCodes.SendFailed);

        await journeys.RecordReminderAsync(settings.OrgId, subject.Id, clock.GetUtcNow().UtcDateTime, ct);
        return new AutomationResult(HostAutomationOutcome.Sent, HostAutomationCodes.Sent);
    }

    public async Task<IReadOnlyList<HostAutomationCase>> PastCasesAsync(HostAutomation settings, CancellationToken ct)
    {
        var stays = await StayAutomationReader.Past(db, settings, clock.GetUtcNow().UtcDateTime)
            .OrderByDescending(b => b.CheckInDate).ThenBy(b => b.Id)
            .Take(StayAutomationReader.PastCases)
            .ToListAsync(ct);
        var ids = stays.Select(b => b.Id).ToList();
        var completed = (await db.GuestCheckInSessions.AsNoTracking()
                .Where(s => s.OrgId == settings.OrgId && ids.Contains(s.BookingId) && s.CompletedAt != null)
                .Select(s => new { s.BookingId, s.CompletedAt })
                .ToListAsync(ct))
            .GroupBy(s => s.BookingId)
            .ToDictionary(g => g.Key, g => g.Min(s => s.CompletedAt!.Value));
        return stays.Select(booking =>
        {
            var at = StayAutomationReader.WouldActAt(booking, settings);
            var code = completed.TryGetValue(booking.Id, out var done) && done <= at ? HostAutomationCodes.DocumentsComplete
                : string.IsNullOrWhiteSpace(booking.Guest?.Email) ? HostAutomationCodes.NoEmail
                : HostAutomationCodes.WouldSend;
            var would = code == HostAutomationCodes.WouldSend;
            return new HostAutomationCase(
                booking.Id, StayAutomationReader.GuestName(booking), booking.Property.Name,
                StayAutomationReader.ArrivalOf(booking), DateOnly.FromDateTime(booking.CheckOutDate), would,
                would ? HostAutomationRules.LocalDay(DateTime.SpecifyKind(at, DateTimeKind.Utc), booking.Property.Timezone) : null, code);
        }).ToList();
    }

    // Host, daily job and automation share the guest: whoever wrote today, the guest is not written to again.
    private async Task<bool> WroteTodayAsync(Booking booking, CancellationToken ct)
    {
        var today = RomeCalendar.TodayAt(clock.GetUtcNow());
        var sessions = await db.GuestCheckInSessions.AsNoTracking()
            .Where(s => s.BookingId == booking.Id && s.OrgId == booking.OrgId)
            .Select(s => new { s.SentAt, s.ReminderSentAt })
            .ToListAsync(ct);
        return sessions.SelectMany(s => new[] { s.SentAt, s.ReminderSentAt })
            .Append(booking.CheckInManualReminderAt)
            .Append(booking.FirstCheckInReminderSentAt)
            .Any(at => at is { } sent && RomeCalendar.TodayAt(new DateTimeOffset(DateTime.SpecifyKind(sent, DateTimeKind.Utc))) >= today);
    }
}
