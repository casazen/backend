using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Octorate;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public class DirectBookingsLinkPushTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task QueueDirectBookings_QueuesOnlyTheDirectStaysOctorateHasNotGot_AndNotAgainWhileTheyWait()
    {
        var h = new OctorateSyncHarness();
        var direct = await h.SeedBookingAsync(bookingCode: "D1RECT0001");
        var roomWasMissing = await h.SeedBookingAsync(bookingCode: "D1RECT0002");
        var inTheHouse = await h.SeedBookingAsync(bookingCode: "D1RECT0003");
        var fromTheSite = await h.SeedBookingAsync(source: BookingSource.Direct, bookingCode: "D1RECT0004");
        var channel = await h.SeedBookingAsync(source: BookingSource.Airbnb, bookingCode: "CHANNEL001");
        var over = await h.SeedBookingAsync(bookingCode: "OVER000001");
        var cancelled = await h.SeedBookingAsync(bookingCode: "CANCEL0001");
        var onOctorate = await h.SeedBookingAsync(bookingCode: "THERE00001");
        var tried = await h.SeedBookingAsync(bookingCode: "TRIED00001");
        var confirming = await h.SeedBookingAsync(bookingCode: "CONFIRM001");
        var otherOrg = await h.SeedBookingAsync(orgId: OctorateSyncHarness.OrgB, bookingCode: "OTHER00001");
        await using (var seed = h.NewDb())
        {
            (await seed.Bookings.SingleAsync(b => b.Id == inTheHouse)).Status = BookingStatus.CheckedIn;
            var stayOver = await seed.Bookings.SingleAsync(b => b.Id == over);
            stayOver.CheckInDate = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc);
            stayOver.CheckOutDate = new DateTime(2026, 11, 5, 0, 0, 0, DateTimeKind.Utc);
            (await seed.Bookings.SingleAsync(b => b.Id == cancelled)).Status = BookingStatus.Cancelled;
            (await seed.Bookings.SingleAsync(b => b.Id == onOctorate)).OctorateReservationId = "130219355";
            seed.OctorateBookingSyncs.AddRange(
                FailedSync(tried, OctorateSyncErrorCodes.Unavailable),
                FailedSync(roomWasMissing, OctorateSyncErrorCodes.RoomNotChosen));
            seed.OutboxEvents.Add(new OutboxEvent
            {
                OrgId = OctorateSyncHarness.OrgA,
                EventType = DomainEventType.BookingConfirmed,
                EntityId = confirming,
                OccurredAt = OctorateSyncHarness.Now.UtcDateTime,
                PayloadJson = "{}",
            });
            await seed.SaveChangesAsync();
        }

        Assert.Equal(4, await QueueAsync(h));

        await using (var read = h.NewDb())
        {
            var queued = await read.OutboxEvents.AsNoTracking()
                .Where(e => e.EventType == DomainEventType.OctorateSyncRequested)
                .ToListAsync();
            Assert.Equal(
                new[] { direct, roomWasMissing, inTheHouse, fromTheSite }.Order(),
                queued.Select(e => e.EntityId).Order());
            Assert.All(queued, e =>
            {
                Assert.Equal(OctorateSyncHarness.OrgA, e.OrgId);
                var payload = JsonSerializer.Deserialize<BookingEventPayload>(e.PayloadJson)!;
                Assert.Equal(BookingEventOrigin.System, payload.Origin);
                Assert.False(payload.Overwrite);
            });
            Assert.DoesNotContain(queued, e => e.EntityId == channel || e.EntityId == otherOrg);
        }

        Assert.Equal(0, await QueueAsync(h));
    }

    [Fact]
    public async Task QueuedDirectBooking_IsCreatedOnOctorateByTheHandlerOfTheCreate()
    {
        var h = new OctorateSyncHarness();
        var bookingId = await h.SeedBookingAsync(bookingCode: "D1RECT0001");
        OctorateReservationCreate? sent = null;
        h.Client
            .Setup(c => c.CreateReservationAsync(It.IsAny<OctorateBookingTarget>(), It.IsAny<OctorateReservationCreate>(), It.IsAny<CancellationToken>()))
            .Callback((OctorateBookingTarget _, OctorateReservationCreate request, CancellationToken _) => sent = request)
            .ReturnsAsync(new OctorateReservation { Id = "130219355", Refer = "D1RECT0001", UpdatedAt = OctorateSyncHarness.Now.UtcDateTime });

        Assert.Equal(1, await QueueAsync(h));

        OutboxEvent queued;
        await using (var read = h.NewDb())
            queued = await read.OutboxEvents.AsNoTracking().SingleAsync();

        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.OctorateConnector)).Returns(true);
        await using (var db = h.NewDb())
        {
            var handler = new OctorateBookingCreateHandler(
                h.Service(db, NullTenantContext.Instance), flags.Object, NullLogger<OctorateBookingCreateHandler>.Instance);
            await handler.HandleAsync(
                new DomainEvent(queued.Id, queued.OrgId, queued.EventType, queued.EntityId, queued.OccurredAt, queued.PayloadJson), Ct);
        }

        Assert.Equal("D1RECT0001", sent?.ExternalReference);
        Assert.Equal("130219355", (await h.ReadBookingAsync(bookingId)).OctorateReservationId);
        Assert.Equal(OctorateSyncState.Synced, (await h.ReadSyncAsync(bookingId))?.State);
        Assert.Equal(0, await QueueAsync(h));
    }

    private static async Task<int> QueueAsync(OctorateSyncHarness h)
    {
        await using var db = h.NewDb();
        return await h.Service(db, NullTenantContext.Instance).QueueDirectBookingsAsync(OctorateSyncHarness.OrgA, h.PropertyId, Ct);
    }

    private static OctorateBookingSync FailedSync(Guid bookingId, string errorCode) => new()
    {
        OrgId = OctorateSyncHarness.OrgA,
        BookingId = bookingId,
        PropertyId = Guid.NewGuid(),
        State = OctorateSyncState.Failed,
        LastOperation = OctorateSyncOperation.Create,
        Attempts = 1,
        ErrorCode = errorCode,
    };
}
