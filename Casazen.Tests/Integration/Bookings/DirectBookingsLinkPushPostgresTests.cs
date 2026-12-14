using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Octorate;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public class DirectBookingsLinkPushPostgresTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 8, 0, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task QueueDirectBookings_SkipsWhatOctorateHasOrIsGetting_OnPostgres()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync("octlink");
        var orgId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        var guestId = Guid.NewGuid();
        var direct = Guid.NewGuid();
        var roomWasMissing = Guid.NewGuid();
        var tried = Guid.NewGuid();
        var confirming = Guid.NewGuid();

        await using (var seed = database.CreateContext())
        {
            seed.Orgs.Add(new OrgEntity
            {
                Id = orgId,
                Name = "Org",
                Slug = "org-" + orgId.ToString("N")[..8],
                DisplayName = "Org",
                ContactEmail = "org@example.com",
                PlanTier = PlanTier.Starter,
            });
            seed.Properties.Add(new Property
            {
                Id = propertyId,
                OrgId = orgId,
                OwnerId = "auth0|owner",
                Name = "Casa del Lago",
                Address = "Via del Lago 1",
                City = "Como",
            });
            seed.Guests.Add(new Guest { Id = guestId, OrgId = orgId, FirstName = "Giulia", LastName = "Rossi", Email = "giulia@example.com" });
            seed.Bookings.AddRange(
                Booking(direct, orgId, propertyId, guestId, "D1RECT0001"),
                Booking(roomWasMissing, orgId, propertyId, guestId, "D1RECT0002"),
                Booking(tried, orgId, propertyId, guestId, "TRIED00001"),
                Booking(confirming, orgId, propertyId, guestId, "CONFIRM001"));
            seed.OctorateBookingSyncs.AddRange(
                Sync(orgId, propertyId, roomWasMissing, OctorateSyncErrorCodes.RoomNotChosen),
                Sync(orgId, propertyId, tried, OctorateSyncErrorCodes.Unavailable));
            seed.OutboxEvents.Add(new OutboxEvent
            {
                OrgId = orgId,
                EventType = DomainEventType.BookingConfirmed,
                EntityId = confirming,
                OccurredAt = Now.UtcDateTime,
                PayloadJson = "{}",
            });
            await seed.SaveChangesAsync();
        }

        await using (var db = database.CreateContext())
            Assert.Equal(2, await Service(db).QueueDirectBookingsAsync(orgId, propertyId, CancellationToken.None));

        await using (var db = database.CreateContext())
        {
            var queued = await db.OutboxEvents.AsNoTracking()
                .Where(e => e.EventType == DomainEventType.OctorateSyncRequested)
                .Select(e => e.EntityId)
                .ToListAsync();
            Assert.Equal(new[] { direct, roomWasMissing }.Order(), queued.Order());
            Assert.Equal(0, await Service(db).QueueDirectBookingsAsync(orgId, propertyId, CancellationToken.None));
        }
    }

    private static BookingOctorateSyncService Service(Casazen.Infrastructure.Data.AppDbContext db)
    {
        var clock = new FixedTimeProvider(Now);
        return new BookingOctorateSyncService(
            db,
            Mock.Of<IOctorateApiClient>(),
            new OctorateOrgScope(NullTenantContext.Instance),
            Mock.Of<IOctorateBookingTargets>(),
            Mock.Of<IInternalActivityService>(),
            new DomainEventRecorder(db, NullTenantContext.Instance, clock),
            new ConfigurationBuilder().Build(),
            clock,
            NullLogger<BookingOctorateSyncService>.Instance);
    }

    private static Booking Booking(Guid id, Guid orgId, Guid propertyId, Guid guestId, string code) => new()
    {
        Id = id,
        OrgId = orgId,
        PropertyId = propertyId,
        GuestId = guestId,
        CheckInDate = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc),
        CheckOutDate = new DateTime(2026, 12, 13, 0, 0, 0, DateTimeKind.Utc),
        NumberOfGuests = 2,
        NumberOfAdults = 2,
        Status = BookingStatus.Confirmed,
        Source = BookingSource.Manual,
        BasePrice = 300m,
        TotalPrice = 300m,
        BookingCode = code,
    };

    private static OctorateBookingSync Sync(Guid orgId, Guid propertyId, Guid bookingId, string errorCode) => new()
    {
        OrgId = orgId,
        BookingId = bookingId,
        PropertyId = propertyId,
        State = OctorateSyncState.Failed,
        LastOperation = OctorateSyncOperation.Create,
        Attempts = 1,
        ErrorCode = errorCode,
    };
}
