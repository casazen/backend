using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration;

public class BookingMovePostgresTests(WorkspaceFeaturesFactory factory) : IClassFixture<WorkspaceFeaturesFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Move_TakesTheStayToAFreeUnitOfTheOrg_WithItsCleaningAndConversation()
    {
        var hostId = $"auth0|move-{Guid.NewGuid():N}";
        var from = await factory.SeedPropertyAsync(hostId);
        var to = await factory.SeedPropertyAsync(hostId);
        var booking = await factory.SeedBookingAsync(from, DateTime.UtcNow.AddDays(20));
        await factory.WithDbAsync(async db =>
        {
            db.StayCleanings.Add(new StayCleaning
            {
                OrgId = booking.OrgId,
                BookingId = booking.Id,
                PropertyId = from.Id,
                CleanerKind = PropertyCleanerKind.Staff,
                ScheduledStartUtc = booking.CheckOutDate.AddHours(10),
            });
            await db.SaveChangesAsync();
        });
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var targets = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}/move-targets");
        Assert.True(targets.GetProperty("movable").GetBoolean());
        var target = Assert.Single(targets.GetProperty("targets").EnumerateArray(), t => t.GetProperty("propertyId").GetGuid() == to.Id);
        Assert.True(target.GetProperty("available").GetBoolean());
        Assert.DoesNotContain(targets.GetProperty("targets").EnumerateArray(), t => t.GetProperty("propertyId").GetGuid() == from.Id);

        var response = await host.PostAsJsonAsync($"/api/bookings/{booking.Id}/move", new { propertyId = to.Id });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var moved = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(from.Id, moved.GetProperty("fromPropertyId").GetGuid());
        Assert.Equal(to.Id, moved.GetProperty("toPropertyId").GetGuid());
        Assert.Equal(0, moved.GetProperty("openServiceRequests").GetInt32());
        await factory.WithDbAsync(async db =>
        {
            var stored = await db.Bookings.IgnoreQueryFilters().AsNoTracking().SingleAsync(b => b.Id == booking.Id);
            Assert.Equal(to.Id, stored.PropertyId);
            Assert.Equal(booking.CheckInDate, stored.CheckInDate);
            Assert.Equal(booking.TotalPrice, stored.TotalPrice);
            var cleaning = await db.StayCleanings.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.BookingId == booking.Id);
            Assert.Equal(to.Id, cleaning.PropertyId);
        });
    }

    [PostgresFact]
    public async Task Move_OntoNightsAlreadyTaken_IsAConflict_AndNothingMoves()
    {
        var hostId = $"auth0|move-taken-{Guid.NewGuid():N}";
        var from = await factory.SeedPropertyAsync(hostId);
        var to = await factory.SeedPropertyAsync(hostId);
        var arrival = DateTime.UtcNow.AddDays(25);
        var booking = await factory.SeedBookingAsync(from, arrival);
        await factory.SeedBookingAsync(to, arrival.AddDays(1));
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var targets = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}/move-targets");
        var response = await host.PostAsJsonAsync($"/api/bookings/{booking.Id}/move", new { propertyId = to.Id });

        Assert.False(Assert.Single(targets.GetProperty("targets").EnumerateArray(), t => t.GetProperty("propertyId").GetGuid() == to.Id)
            .GetProperty("available").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("booking_dates_unavailable", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        await AssertStillOnAsync(booking.Id, from.Id);
    }

    [PostgresFact]
    public async Task Move_AStayOfAChannel_IsRefused()
    {
        var hostId = $"auth0|move-ota-{Guid.NewGuid():N}";
        var from = await factory.SeedPropertyAsync(hostId);
        var to = await factory.SeedPropertyAsync(hostId);
        var booking = await factory.SeedBookingAsync(from, DateTime.UtcNow.AddDays(30), b => b.Source = BookingSource.Airbnb);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var response = await host.PostAsJsonAsync($"/api/bookings/{booking.Id}/move", new { propertyId = to.Id });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("booking_move_on_channel", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        await AssertStillOnAsync(booking.Id, from.Id);
    }

    [PostgresFact]
    public async Task Move_ToAUnitOfAnotherOrg_OrABookingOfAnotherOrg_IsNotFound()
    {
        var hostId = $"auth0|move-scope-{Guid.NewGuid():N}";
        var otherId = $"auth0|move-scope-other-{Guid.NewGuid():N}";
        var from = await factory.SeedPropertyAsync(hostId);
        var foreign = await factory.SeedPropertyAsync(otherId);
        var booking = await factory.SeedBookingAsync(from, DateTime.UtcNow.AddDays(35));
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        using var other = factory.CreateAuthenticatedClient(otherId, Manager);

        var toForeign = await host.PostAsJsonAsync($"/api/bookings/{booking.Id}/move", new { propertyId = foreign.Id });
        var byStranger = await other.PostAsJsonAsync($"/api/bookings/{booking.Id}/move", new { propertyId = foreign.Id });
        var listedByStranger = await other.GetAsync($"/api/bookings/{booking.Id}/move-targets");
        var targets = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}/move-targets");

        Assert.Equal(HttpStatusCode.NotFound, toForeign.StatusCode);
        Assert.Equal("property_not_found", (await toForeign.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.NotFound, byStranger.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, listedByStranger.StatusCode);
        Assert.DoesNotContain(targets.GetProperty("targets").EnumerateArray(), t => t.GetProperty("propertyId").GetGuid() == foreign.Id);
        await AssertStillOnAsync(booking.Id, from.Id);
    }

    private Task AssertStillOnAsync(Guid bookingId, Guid propertyId) =>
        factory.WithDbAsync(async db =>
            Assert.Equal(propertyId, (await db.Bookings.IgnoreQueryFilters().AsNoTracking().SingleAsync(b => b.Id == bookingId)).PropertyId));
}
