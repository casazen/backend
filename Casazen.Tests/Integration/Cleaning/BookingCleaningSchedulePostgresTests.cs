using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Cleaning;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Cleaning;

public sealed class BookingCleaningScheduleFactory : BookingCleaningAssignFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:DashboardTodayCards"] = "true",
        }));
    }
}

public class BookingCleaningSchedulePostgresTests(BookingCleaningScheduleFactory factory, BookingCleaningAssignFactory flagOff)
    : IClassFixture<BookingCleaningScheduleFactory>, IClassFixture<BookingCleaningAssignFactory>
{
    private static string Url(Guid bookingId, string tail = "") => $"/api/bookings/{bookingId}/cleaning{tail}";

    private static DateTime LocalAt(int daysBeforeDeparture, int hour) =>
        DateTime.SpecifyKind(TimeProvider.System.TodayInRome().AddDays(14 - daysBeforeDeparture).AddHours(hour), DateTimeKind.Unspecified);

    [PostgresFact]
    public async Task Assign_WithATimeAndNotes_KeepsThem()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);
        var start = LocalAt(0, 11);

        var id = await AssignAsync(host, world, new { supplierOrgId = world.SupplierOrgId, start, notes = "Chiavi in portineria" });

        var stored = await factory.LoadRequestAsync(id);
        Assert.Equal(RomeCalendar.ToUtc(DateOnly.FromDateTime(start), new TimeOnly(11, 0)), stored.ScheduledStartUtc);
        Assert.Equal("Chiavi in portineria", stored.Notes);
    }

    [PostgresFact]
    public async Task Options_SayWhoIsFreeAtTheTime()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);
        var start = LocalAt(0, 11);
        await AssignAsync(host, world, new { supplierOrgId = world.SupplierOrgId, start });
        await AcceptAsync(world.BookingId);
        var other = await SecondBookingAsync(world);

        var busy = await host.GetFromJsonAsync<JsonElement>(Url(other) + $"?start={start:yyyy-MM-ddTHH:mm}");

        var candidate = Assert.Single(
            busy.GetProperty("candidates").EnumerateArray(), c => c.GetProperty("supplierOrgId").GetGuid() == world.SupplierOrgId);
        Assert.False(candidate.GetProperty("free").GetBoolean());
        Assert.True(candidate.GetProperty("freeFrom").GetDateTime() > start);
    }

    [PostgresFact]
    public async Task Move_AnAcceptedCleaning_TellsTheSupplierOnce_AndClosesTheTodo()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);
        var id = await AssignAsync(host, world, new { supplierOrgId = world.SupplierOrgId, start = LocalAt(0, 11) });
        await AcceptAsync(world.BookingId);
        await RaiseDateChangedAsync(world);
        var before = PushesOf(id);
        var target = LocalAt(1, 9);

        var schedule = await host.GetFromJsonAsync<JsonElement>(Url(world.BookingId, "/schedule") + $"?start={target:yyyy-MM-ddTHH:mm}");
        Assert.True(schedule.GetProperty("canMove").GetBoolean());
        Assert.True(schedule.GetProperty("supplierFree").GetBoolean());

        var first = await host.PutAsJsonAsync(Url(world.BookingId, "/schedule"), new { start = target });
        var text = await first.Content.ReadAsStringAsync();
        Assert.True(first.StatusCode == HttpStatusCode.OK, text);
        var second = await host.PutAsJsonAsync(Url(world.BookingId, "/schedule"), new { start = target });

        Assert.Equal("moved", JsonSerializer.Deserialize<JsonElement>(text).GetProperty("outcome").GetString());
        Assert.Equal("unchanged", (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());
        var stored = await factory.LoadRequestAsync(id);
        Assert.Equal(RomeCalendar.ToUtc(DateOnly.FromDateTime(target), new TimeOnly(9, 0)), stored.ScheduledStartUtc);
        Assert.Equal(ServiceRequestStatus.PresoInCarico, stored.Status);
        Assert.Equal(before + 1, PushesOf(id));
        Assert.Equal(0, await OpenDateChangedAsync(world));
    }

    [PostgresFact]
    public async Task Move_OnBusyHours_IsAConflict_AndKeepsTheTodo()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);
        var other = await SecondBookingAsync(world);
        var busy = LocalAt(0, 15);
        Assert.Equal(
            HttpStatusCode.OK,
            (await host.PutAsJsonAsync(Url(other), new { supplierOrgId = world.SupplierOrgId, start = busy })).StatusCode);
        await AcceptAsync(other);
        var id = await AssignAsync(host, world, new { supplierOrgId = world.SupplierOrgId, start = LocalAt(0, 9) });
        await RaiseDateChangedAsync(world);

        var response = await host.PutAsJsonAsync(Url(world.BookingId, "/schedule"), new { start = busy });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(RomeCalendar.ToUtc(DateOnly.FromDateTime(busy), new TimeOnly(9, 0)), (await factory.LoadRequestAsync(id)).ScheduledStartUtc);
        Assert.Equal(1, await OpenDateChangedAsync(world));
    }

    [PostgresFact]
    public async Task Move_ToThePast_OrOfNothing_IsRefused()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);

        var nothing = await host.PutAsJsonAsync(Url(world.BookingId, "/schedule"), new { start = LocalAt(0, 11) });
        await AssignAsync(host, world, new { supplierOrgId = world.SupplierOrgId });
        var past = await host.PutAsJsonAsync(Url(world.BookingId, "/schedule"), new { start = LocalAt(30, 11) });

        Assert.Equal(HttpStatusCode.NotFound, nothing.StatusCode);
        Assert.Contains(BookingCleaningScheduleRules.NothingToMove, await nothing.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, past.StatusCode);
        Assert.Contains(BookingCleaningScheduleRules.StartInPast, await past.Content.ReadAsStringAsync());
    }

    [PostgresFact]
    public async Task Cancel_Twice_CancelsOnce_AndClosesTheTodo()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);
        var id = await AssignAsync(host, world, new { supplierOrgId = world.SupplierOrgId });
        await RaiseDateChangedAsync(world);

        var first = await host.PostAsJsonAsync(Url(world.BookingId, "/cancel"), new { reason = "Il soggiorno è cambiato" });
        var second = await host.PostAsJsonAsync(Url(world.BookingId, "/cancel"), new { reason = "Il soggiorno è cambiato" });

        Assert.Equal("cancelled", (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());
        Assert.Equal("alreadyCancelled", (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());
        Assert.Equal(ServiceRequestStatus.Annullato, (await factory.LoadRequestAsync(id)).Status);
        Assert.Equal(0, await OpenDateChangedAsync(world));
    }

    [PostgresFact]
    public async Task PlanOwn_Twice_KeepsOnePlan_AndASupplierIsAConflict()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);

        var first = await host.PostAsJsonAsync(Url(world.BookingId, "/own"), new { start = LocalAt(0, 12) });
        var text = await first.Content.ReadAsStringAsync();
        Assert.True(first.StatusCode == HttpStatusCode.OK, text);
        var second = await host.PostAsJsonAsync(Url(world.BookingId, "/own"), new { start = LocalAt(0, 12) });

        Assert.Equal(
            JsonSerializer.Deserialize<JsonElement>(text).GetProperty("activityId").GetGuid(),
            (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("activityId").GetGuid());

        var taken = await ServiceRequestWorlds.SeedAsync(factory);
        using var takenHost = factory.Host(taken);
        await AssignAsync(takenHost, taken, new { supplierOrgId = taken.SupplierOrgId });
        var conflict = await takenHost.PostAsJsonAsync(Url(taken.BookingId, "/own"), new { });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
    }

    [PostgresFact]
    public async Task ByAHostOfAnotherOrg_EverythingIsNotFound()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);
        var id = await AssignAsync(host, world, new { supplierOrgId = world.SupplierOrgId });
        var strangerId = $"auth0|cleaning-schedule-{Guid.NewGuid():N}";
        await factory.SeedOrgForOwnerAsync(strangerId);
        using var stranger = factory.CreateAuthenticatedClient(strangerId, "PropertyOwner");

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(Url(world.BookingId, "/schedule"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PutAsJsonAsync(Url(world.BookingId, "/schedule"), new { start = LocalAt(1, 9) })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync(Url(world.BookingId, "/cancel"), new { reason = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync(Url(world.BookingId, "/own"), new { })).StatusCode);
        Assert.NotEqual(ServiceRequestStatus.Annullato, (await factory.LoadRequestAsync(id)).Status);
    }

    [PostgresFact]
    public async Task ByACollaboratorWithNoProperty_EverythingIsForbidden()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        using var host = factory.Host(world);
        await AssignAsync(host, world, new { supplierOrgId = world.SupplierOrgId });
        var collaboratorId = await OrgTeamHttp.AddMemberAsync(factory, world.HostOrgId, OrgRole.Collaborator, ["short-rent"]);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == collaboratorId)).PropertyScope = PropertyScope.Selected;
            await db.SaveChangesAsync();
        }

        using var collaborator = factory.CreateAuthenticatedClient(collaboratorId);

        Assert.Equal(HttpStatusCode.Forbidden, (await collaborator.GetAsync(Url(world.BookingId, "/schedule"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await collaborator.PutAsJsonAsync(Url(world.BookingId, "/schedule"), new { start = LocalAt(1, 9) })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await collaborator.PostAsJsonAsync(Url(world.BookingId, "/cancel"), new { reason = "x" })).StatusCode);
    }

    [PostgresFact]
    public async Task FlagOff_TheScheduleIsNotFound()
    {
        var world = await ServiceRequestWorlds.SeedAsync(flagOff);
        using var host = flagOff.Host(world);

        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync(Url(world.BookingId, "/schedule"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.PostAsJsonAsync(Url(world.BookingId, "/own"), new { })).StatusCode);
    }

    private static async Task<Guid> AssignAsync(HttpClient host, ServiceRequestWorld world, object body)
    {
        var response = await host.PutAsJsonAsync(Url(world.BookingId), body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        return JsonSerializer.Deserialize<JsonElement>(text).GetProperty("cleaning").GetProperty("serviceRequestId").GetGuid();
    }

    private int PushesOf(Guid requestId) => factory.Notifications.Pushes.Count(p => p.Payload.ServiceRequestId == requestId);

    private async Task AcceptAsync(Guid bookingId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var request = await db.ServiceRequests.IgnoreQueryFilters().SingleAsync(r => r.BookingId == bookingId);
        request.Status = ServiceRequestStatus.PresoInCarico;
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SecondBookingAsync(ServiceRequestWorld world)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var first = await db.Bookings.IgnoreQueryFilters().AsNoTracking().SingleAsync(b => b.Id == world.BookingId);
        var property = new Property
        {
            OwnerId = world.HostUserId,
            OrgId = world.HostOrgId,
            Name = "Seconda Casa TEST",
            Address = $"Via di Prova {Guid.NewGuid():N}",
            City = ServiceRequestWorlds.Comune,
            PostalCode = "00184",
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 2,
            NightlyRate = 80m,
            IsActive = true,
        };
        var booking = new Booking
        {
            OrgId = world.HostOrgId,
            PropertyId = property.Id,
            GuestId = first.GuestId,
            CheckInDate = first.CheckInDate,
            CheckOutDate = first.CheckOutDate,
            NumberOfGuests = 1,
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Direct,
            BasePrice = 200m,
            TotalPrice = 200m,
        };
        db.AddRange(property, booking);
        await db.SaveChangesAsync();
        return booking.Id;
    }

    private async Task RaiseDateChangedAsync(ServiceRequestWorld world)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IInternalActivityService>().CreateAsync(
            new CreateTodoRequest
            {
                Type = ActivityType.CleaningDateChanged,
                Action = ActivityAction.ReviewBooking,
                EntityType = InternalActivity.BookingEntityType,
                EntityId = world.BookingId,
                PropertyId = world.PropertyId,
                OrgId = world.HostOrgId,
                Urgency = ActivityUrgency.High,
                Reason = "TEST",
            },
            CancellationToken.None);
    }

    private async Task<int> OpenDateChangedAsync(ServiceRequestWorld world)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var type = nameof(ActivityType.CleaningDateChanged);
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().InternalActivities.IgnoreQueryFilters()
            .CountAsync(a => a.EntityId == world.BookingId && a.ActivityType == type && a.CompletedAt == null);
    }
}
