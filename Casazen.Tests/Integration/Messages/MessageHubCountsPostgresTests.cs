using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Tests.Integration.Postgres;
using Xunit;

namespace Casazen.Tests.Integration;

public class MessageHubCountsPostgresTests(WorkspaceFeaturesFactory factory) : IClassFixture<WorkspaceFeaturesFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task HubList_CountsEveryViewWithTheCommonFilters_AndOnlyForTheOrg()
    {
        var hostId = $"auth0|inbox-counts-{Guid.NewGuid():N}";
        var otherId = $"auth0|inbox-counts-other-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var foreign = await factory.SeedPropertyAsync(otherId);
        await SeedUnansweredThreadAsync(await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(4)));
        await SeedUnansweredThreadAsync(await factory.SeedBookingAsync(foreign, DateTime.UtcNow.AddDays(4)));
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var guestsView = await host.GetFromJsonAsync<JsonElement>("/api/messages?includeOta=true&suppliers=false");
        var answeredView = await host.GetFromJsonAsync<JsonElement>("/api/messages?includeOta=true&needsReply=false");
        var otherProperty = await host.GetFromJsonAsync<JsonElement>($"/api/messages?includeOta=true&propertyId={foreign.Id}");

        Assert.Equal(1, guestsView.GetProperty("totalCount").GetInt32());
        Assert.Equal(0, answeredView.GetProperty("totalCount").GetInt32());
        foreach (var view in new[] { guestsView, answeredView })
        {
            var counts = view.GetProperty("counts");
            Assert.Equal(1, counts.GetProperty("unread").GetInt32());
            Assert.Equal(1, counts.GetProperty("toRespond").GetInt32());
            Assert.Equal(0, counts.GetProperty("reviews").GetInt32());
            Assert.Equal(0, counts.GetProperty("suppliers").GetInt32());
        }
        Assert.Equal(0, otherProperty.GetProperty("counts").GetProperty("unread").GetInt32());
        Assert.Equal(0, otherProperty.GetProperty("counts").GetProperty("toRespond").GetInt32());
    }

    [PostgresFact]
    public async Task HubList_AnAnonymousCaller_IsRefused()
    {
        using var anonymous = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/messages?includeOta=true")).StatusCode);
    }

    private Task SeedUnansweredThreadAsync(Booking booking) =>
        factory.WithDbAsync(async db =>
        {
            var at = DateTime.UtcNow.AddHours(-2);
            var thread = new GuestThread
            {
                OrgId = booking.OrgId,
                PropertyId = booking.PropertyId,
                BookingId = booking.Id,
                CreatedAt = at,
                LastMessageAt = at,
                LastGuestMessageAt = at,
            };
            db.GuestThreads.Add(thread);
            db.GuestMessages.Add(new GuestMessage
            {
                OrgId = booking.OrgId,
                ThreadId = thread.Id,
                Sender = GuestMessageSender.Guest,
                Text = "A che ora possiamo arrivare? (TEST)",
                CreatedAt = at,
            });
            await db.SaveChangesAsync();
        });
}
