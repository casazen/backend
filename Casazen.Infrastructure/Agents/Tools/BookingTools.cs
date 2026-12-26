using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Bookings;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Properties;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Tools;

internal static class BookingFacts
{
    public const string Gives = "{bookingId, propertyId, property, checkIn: yyyy-MM-dd, checkOut: yyyy-MM-dd, nights, status, channel, guests, adults, children, pets, arrived, noShow}";

    public static object Of(Booking booking)
    {
        var (adults, children) = BookingGuestCounts.Of(booking);
        return new
        {
            bookingId = booking.Id,
            propertyId = booking.PropertyId,
            property = booking.Property?.Name,
            checkIn = DateOnly.FromDateTime(booking.CheckInDate),
            checkOut = DateOnly.FromDateTime(booking.CheckOutDate),
            nights = (booking.CheckOutDate.Date - booking.CheckInDate.Date).Days,
            status = booking.Status,
            channel = booking.Source,
            guests = booking.NumberOfGuests,
            adults,
            children,
            pets = booking.TravelsWithPets,
            expectedArrival = TimeOnly.TryParseExact(booking.ExpectedArrivalTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time.ToString("HH:mm", CultureInfo.InvariantCulture) : null,
            arrived = booking.ArrivedAt is not null || booking.Status is BookingStatus.CheckedIn or BookingStatus.CheckedOut,
            noShow = booking.NoShowAt is not null,
        };
    }
}

public sealed record BookingsSearchInput(DateOnly? From, DateOnly? To, IReadOnlyList<BookingStatus>? Statuses, Guid? PropertyId, int? Limit);

public sealed class BookingsSearchTool(IBookingSearchService bookings, AgentToolReach reach) : AgentTool<BookingsSearchInput>
{
    private const int DefaultLimit = 20;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "bookings.search", 1, AgentToolEffect.Read, "booking.read", null,
        """
        {
          "type": "object",
          "properties": {
            "from": { "type": "string", "format": "date", "description": "First night of the period." },
            "to": { "type": "string", "format": "date", "description": "Last day of the period." },
            "statuses": { "type": "array", "items": { "type": "string", "enum": ["pending", "confirmed", "checkedIn", "checkedOut", "cancelled"] }, "maxItems": 5 },
            "propertyId": { "type": "string", "format": "uuid" },
            "limit": { "type": "integer", "minimum": 1, "maximum": 50 }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "Finds the bookings that touch a period, by status and house. Returns identifiers, dates, number of guests and status, never the names of the guests.")
    {
        Gives = $"{{total, bookings: [{BookingFacts.Gives}]}}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(BookingsSearchInput input, AgentToolCall call, CancellationToken ct)
    {
        var limit = input.Limit ?? DefaultLimit;
        var houses = await reach.OfAsync(call, ct);
        var found = new List<Booking>();
        var total = 0;
        foreach (var house in houses.Ask(input.PropertyId))
        {
            var page = await bookings.SearchAsync(
                houses.Host, new BookingSearchCriteria(input.From, input.To, input.Statuses is { Count: > 0 } ? input.Statuses : null, PropertyId: house, PageSize: limit), ct);
            found.AddRange(page.Items);
            total += page.TotalCount;
        }

        return Done(new { total, bookings = found.OrderBy(booking => booking.CheckInDate).ThenBy(booking => booking.Id).Take(limit).Select(BookingFacts.Of).ToList() });
    }
}

public sealed record BookingsArrivalsInput(int? Days, Guid? PropertyId);

public sealed class BookingsArrivalsTool(AppDbContext db, IBookingSearchService bookings, IPropertyRoomService rooms, AgentToolReach reach, TimeProvider clock) : AgentTool<BookingsArrivalsInput>
{
    public const string Name = "bookings.arrivals";

    private const int DefaultDays = 7;
    private const int MostArrivals = 50;

    private static readonly BookingStatus[] Expected = [BookingStatus.Pending, BookingStatus.Confirmed, BookingStatus.CheckedIn];

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, "booking.read", null,
        """
        {
          "type": "object",
          "properties": {
            "days": { "type": "integer", "minimum": 1, "maximum": 31, "description": "How many days from today. Seven when missing." },
            "propertyId": { "type": "string", "format": "uuid" }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The next arrivals, with the hour from which the guests may enter and the beds to prepare for them. bedsToPrepare is missing when the house does not say which beds it has.")
    {
        Gives = $"{{from, to, arrivals: [{{booking: {BookingFacts.Gives}, enterFrom: HH:mm, bedsToPrepare?}}]}}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(BookingsArrivalsInput input, AgentToolCall call, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(RomeCalendar.TodayAt(clock.GetUtcNow()));
        var until = today.AddDays((input.Days ?? DefaultDays) - 1);
        var houses = await reach.OfAsync(call, ct);
        var found = new List<Booking>();
        foreach (var house in houses.Ask(input.PropertyId))
        {
            var page = await bookings.SearchAsync(
                houses.Host, new BookingSearchCriteria(Statuses: Expected, PropertyId: house, PageSize: MostArrivals, ArrivalFrom: today, ArrivalTo: until), ct);
            found.AddRange(page.Items.Where(booking => booking.NoShowAt is null));
        }

        var arrivals = found.OrderBy(booking => booking.CheckInDate).ThenBy(booking => booking.Id).Take(MostArrivals).ToList();
        var agreed = await AgreedStayTimes.ForBookingsAsync(db.GuestHostExtraOrders.Where(order => order.OrgId == call.OrgId), arrivals.Select(booking => booking.Id), ct);
        var beds = new Dictionary<Guid, IReadOnlyList<RoomBed>>();
        foreach (var property in arrivals.Select(booking => booking.PropertyId).Distinct())
            beds[property] = [.. (await rooms.GetAsync(property, ct) ?? []).SelectMany(room => room.Beds)];

        return Done(new
        {
            from = today,
            to = until,
            arrivals = arrivals.Select(booking => new
            {
                booking = BookingFacts.Of(booking),
                enterFrom = AgreedStayTimes.Resolve(booking.Property.CheckInFrom, booking.Property.CheckOutBy, agreed[(booking.OrgId, booking.Id)]).Arrival.ToString("HH:mm", CultureInfo.InvariantCulture),
                bedsToPrepare = BedsToPrepare.For(beds[booking.PropertyId], booking.NumberOfGuests, BookingGuestCounts.Of(booking).Children),
            }).ToList(),
        });
    }
}

public sealed record BookingInput(Guid BookingId);

public sealed class BookingsGetTool(IBookingRepository bookings, AppDbContext db) : AgentTool<BookingInput>
{
    public override AgentToolDescriptor Descriptor { get; } = new(
        "bookings.get", 1, AgentToolEffect.Read, "booking.read", null,
        """
        {
          "type": "object",
          "properties": { "bookingId": { "type": "string", "format": "uuid" } },
          "required": ["bookingId"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "One booking: house, dates, agreed hours of arrival and departure, number of guests, status. Never the name or the contacts of the guest.")
    {
        Gives = $"{{booking: {BookingFacts.Gives}, enterFrom: HH:mm, leaveBy: HH:mm, earlyCheckIn, lateCheckOut, timeZone}}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(BookingInput input, AgentToolCall call, CancellationToken ct)
    {
        if (await bookings.GetByIdAsync(input.BookingId) is not { } booking || booking.OrgId != call.OrgId)
            return Refused("booking_not_found");

        var times = await AgreedStayTimes.ForBookingAsync(db, call.OrgId, booking.Id, booking.Property.CheckInFrom, booking.Property.CheckOutBy, ct);
        return Done(new
        {
            booking = BookingFacts.Of(booking),
            enterFrom = times.Arrival.ToString("HH:mm", CultureInfo.InvariantCulture),
            leaveBy = times.Departure.ToString("HH:mm", CultureInfo.InvariantCulture),
            earlyCheckIn = times.EarlyCheckIn,
            lateCheckOut = times.LateCheckOut,
            timeZone = booking.Property.Timezone,
        });
    }
}
