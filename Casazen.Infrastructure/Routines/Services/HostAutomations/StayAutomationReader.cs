using Casazen.Core.Entities;
using Casazen.Core.Regulatory;
using Casazen.Core.Routines.Entities;
using Casazen.Core.Routines.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Routines.Services.HostAutomations;

internal static class StayAutomationReader
{
    public const int PastCases = 8;
    private const int PastDays = 120;
    private const int MaxDue = 500;

    public static DateOnly ArrivalOf(Booking booking) => DateOnly.FromDateTime(booking.CheckInDate);

    public static string GuestName(Booking booking) => $"{booking.Guest?.FirstName} {booking.Guest?.LastName}".Trim();

    public static AutomationSubject SubjectOf(Booking booking, string what) => new(
        booking.Id, $"{what}:{booking.Id:N}:{ArrivalOf(booking):yyyyMMdd}", booking.PropertyId, booking.Id, booking.Property?.Timezone);

    public static IQueryable<Booking> Upcoming(AppDbContext db, HostAutomation settings, DateTime nowUtc)
    {
        // One day more on each side: «today» is the day of the home, checked afterwards.
        var today = RomeCalendar.TodayAt(nowUtc);
        var from = today.AddDays(-1);
        var until = today.AddDays(settings.DaysBefore + 1);
        var stays = db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == settings.OrgId && b.Status == BookingStatus.Confirmed && b.NoShowAt == null
                && b.CheckInDate >= from && b.CheckInDate <= until)
            .Include(b => b.Property)
            .AsQueryable();
        if (settings.PropertyIds.Length > 0)
            stays = stays.Where(b => settings.PropertyIds.Contains(b.PropertyId));
        return stays.OrderBy(b => b.CheckInDate).ThenBy(b => b.Id).Take(MaxDue);
    }

    public static IQueryable<Booking> Past(AppDbContext db, HostAutomation settings, DateTime nowUtc)
    {
        var today = RomeCalendar.TodayAt(nowUtc);
        var from = today.AddDays(-PastDays);
        var stays = db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == settings.OrgId && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt == null
                && b.CheckInDate >= from && b.CheckInDate < today)
            .Include(b => b.Property)
            .Include(b => b.Guest)
            .AsQueryable();
        return settings.PropertyIds.Length > 0 ? stays.Where(b => settings.PropertyIds.Contains(b.PropertyId)) : stays;
    }

    public static bool IsDue(Booking booking, HostAutomation settings, DateTime nowUtc) =>
        HostAutomationRules.IsDue(ArrivalOf(booking), settings.DaysBefore, HostAutomationRules.LocalDay(nowUtc, booking.Property?.Timezone));

    // When it would have written: that many days before the arrival, or when the stay was booked if that came later.
    public static DateTime WouldActAt(Booking booking, HostAutomation settings)
    {
        var planned = HostAutomationRules.StartOfDayUtc(ArrivalOf(booking).AddDays(-settings.DaysBefore), booking.Property?.Timezone).AddHours(9);
        return booking.CreatedAt > planned ? booking.CreatedAt : planned;
    }
}
