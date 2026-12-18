using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration;

public class StayTasksPostgresTests(WorkspaceFeaturesFactory factory) : IClassFixture<WorkspaceFeaturesFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Tasks_ListTheCheckInAndPaymentOfTheCallersOrgOnly()
    {
        var hostId = $"auth0|tasks-{Guid.NewGuid():N}";
        var otherId = $"auth0|tasks-other-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var otherProperty = await factory.SeedPropertyAsync(otherId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(2));
        await factory.SeedBookingAsync(otherProperty, DateTime.UtcNow.AddDays(2));
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var page = await host.GetFromJsonAsync<JsonElement>("/api/stay-tasks?who=me");

        var tasks = page.GetProperty("days").EnumerateArray().SelectMany(d => d.GetProperty("tasks").EnumerateArray()).ToList();
        Assert.All(tasks, t => Assert.Equal(booking.Id, t.GetProperty("bookingId").GetGuid()));
        Assert.Contains(tasks, t => t.GetProperty("type").GetString() == "checkin" && t.GetProperty("id").GetString() == $"checkin:{booking.Id}");
        Assert.Contains(tasks, t => t.GetProperty("type").GetString() == "payment" && t.GetProperty("canDecide").GetBoolean());
        Assert.True(page.GetProperty("counts").GetProperty("me").GetInt32() >= 2);
    }

    [PostgresFact]
    public async Task Tasks_RefuseATooLongPeriod()
    {
        var hostId = $"auth0|tasks-period-{Guid.NewGuid():N}";
        await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var response = await host.GetAsync("/api/stay-tasks?from=2026-01-01&to=2026-04-01");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [PostgresFact]
    public async Task Remind_TwiceWithinTwelveHours_IsTooSoon_AndAnotherOrgGets404()
    {
        var hostId = $"auth0|remind-{Guid.NewGuid():N}";
        var otherId = $"auth0|remind-other-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var otherProperty = await factory.SeedPropertyAsync(otherId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(5), b => b.CheckInManualReminderAt = DateTime.UtcNow.AddHours(-1));
        await factory.WithDbAsync(async db =>
        {
            foreach (var org in await db.Orgs.Where(o => o.Id == property.OrgId || o.Id == otherProperty.OrgId).ToListAsync())
                CommercialTestWorkspace.Activate(org, "identification");
            await db.SaveChangesAsync();
        });
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        using var other = factory.CreateAuthenticatedClient(otherId, Manager);

        var soon = await host.PostAsync($"/api/bookings/{booking.Id}/checkin/remind", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, soon.StatusCode);
        Assert.Contains("checkin_reminder_too_soon", await soon.Content.ReadAsStringAsync());

        var foreign = await other.PostAsync($"/api/bookings/{booking.Id}/checkin/remind", null);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }
}
