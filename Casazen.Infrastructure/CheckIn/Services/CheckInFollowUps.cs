using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

internal static class CheckInFollowUps
{
    internal sealed record Arrival(Booking Booking, DateTime DueAt, bool IdentityPending);

    public static bool IdentityEnabled(IFeatureFlags? flags) =>
        flags?.IsEnabled(FeatureFlags.ScheduledArrivalAccess) == true
        || (flags?.IsEnabled(FeatureFlags.CheckInFollowUp) == true && flags.IsEnabled(FeatureFlags.CheckInIdentityVerification));

    public static async Task<List<Booking>> MissingAsync(AppDbContext db, IStayGuestService guests,
        DateTime today, HostScope? scope, CancellationToken ct)
    {
        var lastArrival = today.AddDays(2);
        var query = db.Bookings.AsNoTracking().Where(OpenableStayRules.CanShow)
            .Where(b => b.Status == BookingStatus.Confirmed && b.NoShowAt == null && b.ArrivedAt == null &&
                b.CheckInDate >= today && b.CheckInDate <= lastArrival &&
                !db.AlloggiatiWebReports.Any(r => r.BookingId == b.Id &&
                    (r.Status == AlloggiatiWebStatus.Inviato || r.Status == AlloggiatiWebStatus.InviatoManualmente)));
        if (scope is not null)
            query = query.Where(b => b.OrgId == scope.OrgId).InScope(scope);

        var bookings = await query.Include(b => b.Property).Include(b => b.Guest).ToListAsync(ct);
        if (bookings.Count == 0) return [];
        var records = await guests.GetForBookingsAsync(bookings, ct);
        return bookings.Where(b => !SwissGuestRecordRules.HasAllGuests(b, records[b.Id])
            && !GuestCheckInReminderActions.NeedsDocument(b, records[b.Id])).ToList();
    }

    public static async Task<IReadOnlyList<Arrival>> DueAtArrivalAsync(AppDbContext db, IFeatureFlags? flags,
        HostScope scope, DateTime now, CancellationToken ct)
    {
        var todayInRome = RomeCalendar.TodayAt(now);
        var firstPossibleDeparture = todayInRome.AddDays(-2);
        var lastPossibleArrival = todayInRome.AddDays(1);
        var sessions = db.GuestCheckInSessions.Where(s => s.OrgId == scope.OrgId);
        var operatorQueue = sessions.Unanswered(db);
        var arrivalAccess = flags?.IsEnabled(FeatureFlags.ScheduledArrivalAccess) == true;
        var stays = await db.Bookings.AsNoTracking().Where(OpenableStayRules.CanShow)
            .Where(b => b.OrgId == scope.OrgId && b.NoShowAt == null && b.Guest.DataAnonymizedDate == null
                && (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn)
                && b.CheckOutDate >= firstPossibleDeparture && b.CheckInDate <= lastPossibleArrival
                && (sessions.Any(s => s.BookingId == b.Id) || (arrivalAccess
                    && db.PropertyAccessCodes.Any(c => c.OrgId == scope.OrgId && c.PropertyId == b.PropertyId)))
                && !operatorQueue.Any(s => s.BookingId == b.Id))
            .InScope(scope).Include(b => b.Property).Include(b => b.Guest)
            .Select(b => new
            {
                Booking = b,
                Completed = sessions.Any(s => s.BookingId == b.Id
                    && (s.Status == GuestCheckInSessionStatus.Completo || s.Status == GuestCheckInSessionStatus.AlloggiatiInviato)),
                Latest = db.BiometricVerificationLogs.Where(log => log.OrgId == scope.OrgId && log.BookingId == b.Id)
                    .OrderByDescending(log => log.CreatedAt)
                    .Select(log => (BiometricOutcome?)log.Outcome).FirstOrDefault(),
            })
            .ToListAsync(ct);

        var agreements = await AgreedStayTimes.ForBookingsAsync(db.GuestHostExtraOrders, stays.Select(b => b.Booking.Id), ct);
        var due = new List<Arrival>();
        foreach (var stay in stays)
        {
            if (stay.Latest == BiometricOutcome.Accept && stay.Completed)
                continue;

            var booking = stay.Booking;
            var arrivalAt = ArrivalAccessRules.StartsAt(booking, agreements);
            var localToday = ArrivalAccessRules.LocalDate(booking, now);
            if (arrivalAt <= now && localToday < DateOnly.FromDateTime(booking.CheckOutDate))
                due.Add(new Arrival(booking, arrivalAt, stay.Latest != BiometricOutcome.Accept));
        }

        return due;
    }
}
