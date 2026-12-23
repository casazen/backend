using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Tests.Integration.Postgres;
using Xunit;

namespace Casazen.Tests.Integration;

public class BookingLabelsPostgresTests(OrgSettingsPanelsFactory factory) : IClassFixture<OrgSettingsPanelsFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Labels_AreCreatedPutOnStaysFilteredAndDeleted()
    {
        var (host, property) = await HostAsync("flow");
        var stay = await factory.SeedStayAsync(property, DateTime.UtcNow.AddDays(20));
        var plain = await factory.SeedStayAsync(property, DateTime.UtcNow.AddDays(30));
        var family = await CreateAsync(host, "Famiglia", "#1a7f5a");
        var regular = await CreateAsync(host, "Abituale", "#7A3E9D");

        var put = await host.PutAsJsonAsync($"/api/bookings/{stay.Id}/labels", new { labelIds = new[] { regular, family, family } });
        Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync());
        Assert.Equal(["Famiglia", "Abituale"], Names(await OrgSettingsPanelsFactory.JsonAsync(put)));
        Assert.Equal(["Famiglia", "Abituale"], Names(await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{stay.Id}/labels")));

        var labels = await host.GetFromJsonAsync<JsonElement>("/api/booking-labels");
        Assert.Equal([1, 1], labels.EnumerateArray().Select(l => l.GetProperty("bookingCount").GetInt32()));
        Assert.Equal("#1A7F5A", labels[0].GetProperty("color").GetString());

        foreach (var url in new[] { "/api/bookings", "/api/bookings/search" })
        {
            var all = Items(await host.GetFromJsonAsync<JsonElement>(url));
            Assert.Equal(2, all.Count);
            Assert.Equal(["Famiglia", "Abituale"], Names(all.Single(b => b.GetProperty("id").GetGuid() == stay.Id).GetProperty("labels")));
            Assert.Empty(Names(all.Single(b => b.GetProperty("id").GetGuid() == plain.Id).GetProperty("labels")));
            Assert.Equal([stay.Id], Items(await host.GetFromJsonAsync<JsonElement>($"{url}?labelId={family}")).Select(b => b.GetProperty("id").GetGuid()));
        }

        Assert.Equal(1, (await host.GetFromJsonAsync<JsonElement>($"/api/bookings/counts?labelId={family}")).GetProperty("all").GetInt32());

        var renamed = await OrgSettingsPanelsFactory.JsonAsync(await host.PutAsJsonAsync($"/api/booking-labels/{family}", new { name = "FAMIGLIA", color = "#000000" }));
        Assert.Equal(("FAMIGLIA", 1), (renamed.GetProperty("name").GetString(), renamed.GetProperty("bookingCount").GetInt32()));

        Assert.Equal(HttpStatusCode.NoContent, (await host.DeleteAsync($"/api/booking-labels/{family}")).StatusCode);
        Assert.Equal(["Abituale"], Names(await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{stay.Id}/labels")));
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync($"/api/bookings/{stay.Id}")).StatusCode);
    }

    [PostgresFact]
    public async Task Labels_InvalidOrRepeatedNames_AreRefused()
    {
        var (host, _) = await HostAsync("invalid");
        await CreateAsync(host, "Vip", "#112233");

        Assert.Equal(HttpStatusCode.Conflict, (await host.PostAsJsonAsync("/api/booking-labels", new { name = " vip ", color = "#445566" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.PostAsJsonAsync("/api/booking-labels", new { name = new string('a', 31), color = "#445566" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.PostAsJsonAsync("/api/booking-labels", new { name = " ", color = "#445566" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.PostAsJsonAsync("/api/booking-labels", new { name = "Nuova", color = "rosso" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.PostAsJsonAsync("/api/booking-labels", new { name = "Nuova" })).StatusCode);
    }

    [PostgresFact]
    public async Task Labels_StayInTheOrgAndInTheReachOfTheCaller()
    {
        var (host, property) = await HostAsync("scope");
        var (other, otherProperty) = await HostAsync("scope-other");
        var stay = await factory.SeedStayAsync(property, DateTime.UtcNow.AddDays(20));
        var otherStay = await factory.SeedStayAsync(otherProperty, DateTime.UtcNow.AddDays(20));
        var label = await CreateAsync(host, "Vip", "#112233");
        await host.PutAsJsonAsync($"/api/bookings/{stay.Id}/labels", new { labelIds = new[] { label } });
        var colleagueId = $"auth0|labels-colleague-{Guid.NewGuid():N}";
        await factory.SeedMemberAsync(property.OrgId, colleagueId);
        using var colleague = factory.CreateAuthenticatedClient(colleagueId, "PropertyOwner");

        Assert.Empty((await other.GetFromJsonAsync<JsonElement>("/api/booking-labels")).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsJsonAsync($"/api/booking-labels/{label}", new { name = "X", color = "#112233" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/booking-labels/{label}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/bookings/{stay.Id}/labels")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsJsonAsync($"/api/bookings/{otherStay.Id}/labels", new { labelIds = new[] { label } })).StatusCode);
        Assert.Empty(Items(await other.GetFromJsonAsync<JsonElement>($"/api/bookings?labelId={label}")));

        var seen = (await colleague.GetFromJsonAsync<JsonElement>("/api/booking-labels")).EnumerateArray().Single();
        Assert.Equal(0, seen.GetProperty("bookingCount").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await colleague.PostAsJsonAsync("/api/booking-labels", new { name = "Mia", color = "#112233" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await colleague.PutAsJsonAsync($"/api/bookings/{stay.Id}/labels", new { labelIds = Array.Empty<Guid>() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PutAsJsonAsync($"/api/bookings/{stay.Id}/labels", new { })).StatusCode);
    }

    private async Task<(HttpClient Client, Property Property)> HostAsync(string name)
    {
        var hostId = $"auth0|labels-{name}-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        return (factory.CreateAuthenticatedClient(hostId, Manager), property);
    }

    private static async Task<Guid> CreateAsync(HttpClient host, string name, string color)
    {
        var response = await host.PostAsJsonAsync("/api/booking-labels", new { name, color });
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await OrgSettingsPanelsFactory.JsonAsync(response)).GetProperty("id").GetGuid();
    }

    private static List<string?> Names(JsonElement labels) => [.. labels.EnumerateArray().Select(l => l.GetProperty("name").GetString())];

    private static List<JsonElement> Items(JsonElement page) => [.. page.GetProperty("items").EnumerateArray()];
}
