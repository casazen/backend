using Casazen.Core.Authorization;
using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Tools;

public sealed record GuestRequestsInput(Guid? BookingId, Guid? PropertyId);

public sealed class GuestRequestsTool(AppDbContext db, AgentToolReach reach, TimeProvider clock) : AgentTool<GuestRequestsInput>
{
    private const int Most = 50;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "guests.requests", 1, AgentToolEffect.Read, "booking.read", null,
        """
        {
          "type": "object",
          "properties": {
            "bookingId": { "type": "string", "format": "uuid" },
            "propertyId": { "type": "string", "format": "uuid" }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "What the guests are waiting for an answer on: other dates or number of guests, and extras such as an early arrival. Only reads: it answers nobody and changes nothing.")
    {
        Gives = "{stayChanges: [{requestId, bookingId, propertyId, fromDates: {checkIn, checkOut}, toDates: {checkIn, checkOut}, adults, children, totalNow, totalAfter, currency, askedAt}], extras: [{requestId, bookingId, propertyId, kind, time?, quantity, amount, currency, askedAt}]}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(GuestRequestsInput input, AgentToolCall call, CancellationToken ct)
    {
        var houses = await reach.OfAsync(call, ct);
        var today = clock.TodayInRome();
        var stays = db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == call.OrgId && b.CheckOutDate >= today)
            .Where(b => input.BookingId == null || b.Id == input.BookingId)
            .Where(b => input.PropertyId == null || b.PropertyId == input.PropertyId)
            .Where(b => houses.PropertyIds == null || houses.PropertyIds.Contains(b.PropertyId))
            .InScope(houses.Host);

        var changes = await db.GuestStayChanges.AsNoTracking()
            .Where(change => change.OrgId == call.OrgId && change.ApprovedAt == null && change.RejectedAt == null)
            .Join(stays, change => change.BookingId, booking => booking.Id, (change, booking) => new { change, booking.PropertyId })
            .OrderBy(row => row.change.CreatedAt)
            .Take(Most)
            .ToListAsync(ct);
        var extras = await db.GuestHostExtraOrders.AsNoTracking()
            .Where(order => order.OrgId == call.OrgId && order.Status == GuestHostExtraStatus.Requested)
            .Join(stays, order => order.BookingId, booking => booking.Id, (order, booking) => new { order, booking.PropertyId })
            .OrderBy(row => row.order.CreatedAt)
            .Take(Most)
            .ToListAsync(ct);

        return Done(new
        {
            stayChanges = changes.Select(row => new
            {
                requestId = row.change.Id,
                bookingId = row.change.BookingId,
                propertyId = row.PropertyId,
                fromDates = new { checkIn = DateOnly.FromDateTime(row.change.OriginalArrival), checkOut = DateOnly.FromDateTime(row.change.OriginalDeparture) },
                toDates = new { checkIn = DateOnly.FromDateTime(row.change.Arrival), checkOut = DateOnly.FromDateTime(row.change.Departure) },
                adults = row.change.Adults,
                children = row.change.ChildrenAges.Length,
                totalNow = row.change.OriginalTotal,
                totalAfter = row.change.ProposedTotal,
                currency = row.change.Currency,
                askedAt = row.change.CreatedAt,
            }).ToList(),
            extras = extras.Select(row => new
            {
                requestId = row.order.Id,
                bookingId = row.order.BookingId,
                propertyId = row.PropertyId,
                kind = row.order.AgreedCalendar switch
                {
                    GuestHostExtraCalendar.EarlyCheckIn => "earlyCheckIn",
                    GuestHostExtraCalendar.LateCheckOut => "lateCheckOut",
                    _ => "extra",
                },
                time = row.order.AgreedTime?.ToString("HH:mm", CultureInfo.InvariantCulture),
                quantity = row.order.Quantity,
                amount = row.order.Amount,
                currency = row.order.Currency,
                askedAt = row.order.CreatedAt,
            }).ToList(),
        });
    }
}
