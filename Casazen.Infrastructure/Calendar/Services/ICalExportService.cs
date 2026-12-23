using System.Linq.Expressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services.ICal;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// Content of the public iCal export of a property (<c>GET /api/public/ical/{token}</c>, #294, PC-12, A2-22), read by
/// the OTAs to close the dates taken on CasaZen. See <c>docs/documentazione-tecnica.md#3-immobili-pms-e-calendario</c>.
/// <list type="bullet">
/// <item><b>Which bookings</b>: those that take their dates by the occupancy rule of the booking site (BK-05,
/// <see cref="CheckoutHolds.OccupiesDates"/>: not cancelled, not an expired checkout hold), minus a pending "pay at the
/// property" request (<see cref="OnSiteRequests.IsExportedToOtas"/>, BK-06) and minus the stays that came from an OTA
/// (<see cref="ExportsBooking"/>). The caller filters with those expressions.</item>
/// <item><b>Which blocks</b>: the manual blocks of the host only (<see cref="ExportsBlock"/>). Blocks imported from an
/// OTA feed never go back out: an OTA would read its own reservations back (echo: a reservation cancelled on Airbnb
/// stays closed on Airbnb), and the export has one URL per property, so it cannot tell which channel is reading it.
/// Each OTA learns about the other OTAs from their own feeds.</item>
/// <item><b>Format</b>: all-day events (<c>VALUE=DATE</c>, DTEND = departure day), UID stable per stay or block, SUMMARY
/// always the neutral text given by the caller: never a guest name, an email, a note or an imported SUMMARY.</item>
/// </list>
/// </summary>
public class ICalExportService
{
    private static readonly IReadOnlyList<BookingSource> OtaSources =
        Enum.GetValues<BookingSource>().Where(FiscalCopy.IsOtaBookingSource).ToList();

    public static Expression<Func<Booking, bool>> ExportsBooking { get; } = b => !OtaSources.Contains(b.Source);

    public static Expression<Func<CalendarBlock, bool>> ExportsBlock { get; } =
        b => b.Source == CalendarBlockSource.Manual && b.FeedId == null;

    private static readonly Func<Booking, bool> ExportsBookingCompiled = ExportsBooking.Compile();
    private static readonly Func<CalendarBlock, bool> ExportsBlockCompiled = ExportsBlock.Compile();

    /// <summary>
    /// The feed of <paramref name="bookings"/> (already filtered by occupancy, see the class remarks) and
    /// <paramref name="blocks"/>. Bookings from an OTA, cancelled bookings and imported blocks are left out here too.
    /// A stay or block that takes no night (end date not after start date, the rule of <see cref="PropertyOccupancy"/>)
    /// is left out. Events are ordered by date, then UID.
    /// </summary>
    /// <param name="busySummary">SUMMARY of every event, localized by the caller ("Occupato" / "Booked").</param>
    /// <param name="propertyCurrency">ISO 4217 currency code of the property (e.g. "EUR", "CHF"); null defaults to "EUR" (ADR-002-R7, NF-02).</param>
    public string BuildPropertyFeed(IEnumerable<Booking> bookings, IEnumerable<CalendarBlock> blocks, string busySummary, string? propertyCurrency = null,
        IEnumerable<DateOnly>? nightsClosedToSale = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(busySummary);

        var currency = string.IsNullOrWhiteSpace(propertyCurrency) ? "EUR" : propertyCurrency;
        var events = new List<ICalFeedEvent>();

        foreach (var booking in bookings.Where(b => b.Status != BookingStatus.Cancelled).Where(ExportsBookingCompiled))
            AddEvent(events, BookingUid(booking.Id), booking.CheckInDate, booking.CheckOutDate, busySummary, currency);

        foreach (var block in blocks.Where(ExportsBlockCompiled))
            AddEvent(events, BlockUid(block.Id), block.StartUtc, block.EndUtc, busySummary, currency);

        foreach (var (first, end) in RunsOf(nightsClosedToSale ?? []))
            events.Add(new ICalFeedEvent(ClosedToSaleUid(first), first, end, busySummary, currency));

        return ICalFeedWriter.Write(events
            .OrderBy(e => e.StartDate)
            .ThenBy(e => e.Uid, StringComparer.Ordinal));
    }

    /// <summary>UID of a booking's event; unchanged since #294, so the events already read by the OTAs keep their identity.</summary>
    public static string BookingUid(Guid bookingId) => $"booking-{bookingId}";

    public static string BlockUid(Guid blockId) => $"block-{blockId}";

    public static string ClosedToSaleUid(DateOnly firstNight) => $"closed-{firstNight:yyyyMMdd}";

    private static IEnumerable<(DateOnly First, DateOnly End)> RunsOf(IEnumerable<DateOnly> nights)
    {
        (DateOnly First, DateOnly End)? run = null;
        foreach (var night in nights.Distinct().Order())
        {
            if (run is { } open && open.End == night)
            {
                run = (open.First, night.AddDays(1));
                continue;
            }

            if (run is { } ended)
                yield return ended;

            run = (night, night.AddDays(1));
        }

        if (run is { } last)
            yield return last;
    }

    private static void AddEvent(List<ICalFeedEvent> events, string uid, DateTime start, DateTime end, string summary, string currency)
    {
        var startDate = DateOnly.FromDateTime(start.Date);
        var endDate = DateOnly.FromDateTime(end.Date);
        if (endDate > startDate)
            events.Add(new ICalFeedEvent(uid, startDate, endDate, summary, currency));
    }
}
