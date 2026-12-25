using Casazen.Core.Entities;
using Casazen.Core.Utilities;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Ross1000;

/// <param name="Present">The guests who sleep there that night.</param>
public sealed record Ross1000DayTotals(DateOnly Day, int Arrivals, int Departures, int Present);

/// <param name="StaysToComplete">Stays without an actual arrival, an actual departure or all their guests: the numbers are not certain until then.</param>
public sealed record Ross1000MonthTotals(IReadOnlyList<Ross1000DayTotals> Days, int StaysToComplete);

public sealed partial class Ross1000DayService
{
    /// <summary>The numbers of a closed month, counted as the direct link counts them, for any region: they need no address and no credentials.</summary>
    public async Task<Ross1000MonthTotals> TotalsAsync(Guid org, Guid property, DateOnly month, CancellationToken ct)
    {
        var from = new DateOnly(month.Year, month.Month, 1);
        var to = from.AddMonths(1).AddDays(-1);
        if (to >= clock.TodayInRomeAsDateOnly())
            throw new Ross1000Problem("route_or_day");

        var stays = (await StaysAsync(org, property, from, to, ct)).Where(b => Touches(b, from, to)).ToList();
        var (start, end) = StoredDays(from, to);
        var neverArrived = await db.Bookings.AsNoTracking()
            .CountAsync(b => b.OrgId == org && b.PropertyId == property && b.Status == BookingStatus.Confirmed && b.NoShowAt == null && b.CheckInDate < end && b.CheckOutDate >= start, ct);

        var days = new List<Ross1000DayTotals>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            days.Add(new Ross1000DayTotals(
                day,
                stays.Where(b => b.ArrivedAt is { } at && RomeCalendar.DateInRome(at) == day).Sum(b => b.NumberOfGuests),
                stays.Where(b => b.CheckedOutAt is { } at && RomeCalendar.DateInRome(at) == day).Sum(b => b.NumberOfGuests),
                stays.Where(b => SleepsThere(b, day)).Sum(b => b.NumberOfGuests)));
        }

        return new Ross1000MonthTotals(days, neverArrived + stays.Count(b => IsIncomplete(b, to)));
    }

    // Whoever left before the month began, and was never marked as gone, says nothing of it.
    private static bool Touches(Booking stay, DateOnly from, DateOnly to) =>
        (stay.ArrivedAt is { } arrived ? RomeCalendar.DateInRome(arrived) : DateOnly.FromDateTime(stay.CheckInDate)) <= to
        && (stay.CheckedOutAt is { } left ? RomeCalendar.DateInRome(left) : DateOnly.FromDateTime(stay.CheckOutDate)) >= from;

    private static bool IsIncomplete(Booking stay, DateOnly to) =>
        stay.ArrivedAt is null
        || (stay.CheckedOutAt is null && DateOnly.FromDateTime(stay.CheckOutDate) <= to)
        || stay.StayGuests.Count == 0
        || stay.StayGuests.Count != stay.NumberOfGuests;
}
