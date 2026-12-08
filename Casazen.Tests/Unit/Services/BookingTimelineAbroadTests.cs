using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class BookingTimelineAbroadTests : IAsyncLifetime
{
    private readonly AppDbContext _db = HostScopeScenario.NewInMemoryDb();
    private HostScopeWorld _world = null!;

    public async Task InitializeAsync() => _world = await HostScopeScenario.SeedAsync(_db);

    public async Task DisposeAsync() => await _db.DisposeAsync();

    [Theory]
    [InlineData("IT", true)]
    [InlineData("CH", false)]
    public async Task GetAsync_StayPastItsArrivalDay_HasAnAlloggiatiEntryOnlyForAPropertyInItaly(string country, bool hasAlloggiati)
    {
        (await _db.Properties.FindAsync(_world.Granted.Id))!.Country = country;
        var guest = new Guest { OrgId = _world.OrgId, FirstName = "Anna", LastName = "Test", Email = $"{Guid.NewGuid():N}@example.com" };
        var stay = new Booking
        {
            OrgId = _world.OrgId,
            PropertyId = _world.Granted.Id,
            GuestId = guest.Id,
            CheckInDate = HostScopeScenario.Day(2026, 10, 8),
            CheckOutDate = HostScopeScenario.Day(2026, 10, 11),
            NumberOfGuests = 2,
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Manual,
            BasePrice = 300m,
            TotalPrice = 300m,
        };
        _db.Guests.Add(guest);
        _db.Bookings.Add(stay);
        await _db.SaveChangesAsync();

        var timeline = await new BookingTimelineService(_db, new Casazen.Tests.Unit.FakeTimeProvider(HostScopeScenario.Now)).GetAsync(stay.Id, includeAmounts: false);

        Assert.NotNull(timeline);
        Assert.Equal(hasAlloggiati, timeline.Any(e => e.Kind == BookingTimelineKind.Alloggiati));
    }
}
