using Casazen.Core.Bookings;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Web.DTOs;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class HostCalendarOriginTests : IAsyncLifetime
{
    private readonly AppDbContext _db = HostScopeScenario.NewInMemoryDb();
    private HostScopeWorld _world = null!;

    public async Task InitializeAsync() => _world = await HostScopeScenario.SeedAsync(_db);

    public async Task DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task GetCalendarAsync_DirectBookings_SayWhetherTheyCameFromTheAgencySiteOrFromCasaZensSite()
    {
        var agencyStay = await DirectRequestOfAsync(_world.Granted);
        agencyStay.AttributionSource = BookingAttribution.AgencySiteSource;
        var casaZenStay = await DirectRequestOfAsync(_world.Hidden);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var calendar = await Service().GetCalendarAsync(
            _world.OrgWide,
            new HostCalendarQuery(new DateOnly(2026, 10, 1), new DateOnly(2026, 11, 30)));

        var stays = calendar.Items.OfType<BookingCalendarItem>().ToDictionary(item => item.Id);
        Assert.Equal(BookingOrigin.AgencySite, stays[agencyStay.Id].Origin);
        Assert.Equal(BookingOrigin.CasaZenSite, stays[casaZenStay.Id].Origin);
        Assert.Equal(BookingChannel.Direct, stays[agencyStay.Id].Channel);
        Assert.All(
            stays.Values.Where(item => item.Id != agencyStay.Id && item.Id != casaZenStay.Id),
            item => Assert.Equal(BookingOrigin.Manual, item.Origin));
        Assert.Equal(BookingOrigin.AgencySite, HostCalendarItemDto.Of(stays[agencyStay.Id]).Origin);
    }

    [Fact]
    public void HostCalendarItemDto_ItemsThatAreNotBookings_HaveNoOrigin()
    {
        var block = new BlockCalendarItem(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 2), CalendarBlockReason.Owner, null);

        Assert.Null(HostCalendarItemDto.Of(block).Origin);
    }

    private HostCalendarService Service() =>
        new(_db, timeProvider: new FakeTimeProvider(HostScopeScenario.Now));

    private Task<Booking> DirectRequestOfAsync(Property property) =>
        _db.Bookings.SingleAsync(b => b.PropertyId == property.Id && b.Source == BookingSource.Direct);
}
