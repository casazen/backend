using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Utilities;
using Casazen.Tests.Integration.Postgres;
using Xunit;

namespace Casazen.Tests.Integration;

public class PropertyPlannerPostgresTests(WorkspaceFeaturesFactory factory) : IClassFixture<WorkspaceFeaturesFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Groups_AndPlannerIdentity_RoundTripAndStayInTheOrg()
    {
        var hostId = $"auth0|planner-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var created = await host.PostAsJsonAsync("/api/property-groups", new { name = "Lago", color = "#1a7f5a" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var group = await created.Content.ReadFromJsonAsync<JsonElement>();
        var groupId = group.GetProperty("id").GetGuid();
        Assert.Equal("#1A7F5A", group.GetProperty("color").GetString());

        var duplicate = await host.PostAsJsonAsync("/api/property-groups", new { name = "lago", color = "#000000" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var identity = await host.PutAsJsonAsync($"/api/properties/{property.Id}/planner-identity",
            new { shortCode = " blr ", plannerName = "Bilocale Lago", groupId });
        Assert.Equal(HttpStatusCode.OK, identity.StatusCode);
        var saved = await identity.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("BLR", saved.GetProperty("shortCode").GetString());

        var detail = await host.GetFromJsonAsync<JsonElement>($"/api/properties/{property.Id}");
        Assert.Equal("BLR", detail.GetProperty("shortCode").GetString());
        Assert.Equal(groupId, detail.GetProperty("groupId").GetGuid());

        var groups = await host.GetFromJsonAsync<JsonElement>("/api/property-groups");
        Assert.Equal(1, groups.EnumerateArray().Single().GetProperty("propertyCount").GetInt32());

        var invalid = await host.PutAsJsonAsync($"/api/properties/{property.Id}/planner-identity", new { shortCode = "TOOLONG" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
    }

    [PostgresFact]
    public async Task PlannerIdentity_ShortCodeTakenInTheSameOrg_Conflict()
    {
        var hostId = $"auth0|planner-dup-{Guid.NewGuid():N}";
        var first = await factory.SeedPropertyAsync(hostId);
        var second = await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        Assert.Equal(HttpStatusCode.OK, (await host.PutAsJsonAsync($"/api/properties/{first.Id}/planner-identity", new { shortCode = "AB" })).StatusCode);
        var taken = await host.PutAsJsonAsync($"/api/properties/{second.Id}/planner-identity", new { shortCode = "ab" });

        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
    }

    [PostgresFact]
    public async Task AnotherOrg_CannotSeeOrUseTheGroupOrTheProperty()
    {
        var hostId = $"auth0|planner-a-{Guid.NewGuid():N}";
        var otherId = $"auth0|planner-b-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var otherProperty = await factory.SeedPropertyAsync(otherId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        using var other = factory.CreateAuthenticatedClient(otherId, Manager);
        var group = await (await host.PostAsJsonAsync("/api/property-groups", new { name = "Centro", color = "#112233" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var groupId = group.GetProperty("id").GetGuid();

        Assert.Empty((await other.GetFromJsonAsync<JsonElement>("/api/property-groups")).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/property-groups/{groupId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.PutAsJsonAsync($"/api/properties/{property.Id}/planner-identity", new { shortCode = "XX" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.PutAsJsonAsync($"/api/properties/{otherProperty.Id}/planner-identity", new { groupId })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/properties/{property.Id}/completeness")).StatusCode);
    }

    [PostgresFact]
    public async Task Completeness_ListsThirteenSectionsAndTheTimes()
    {
        var hostId = $"auth0|planner-c-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var report = await host.GetFromJsonAsync<JsonElement>($"/api/properties/{property.Id}/completeness");

        Assert.Equal(13, report.GetProperty("sections").GetArrayLength());
        var general = report.GetProperty("sections").EnumerateArray().First(s => s.GetProperty("key").GetString() == "general");
        Assert.Contains("short_code", general.GetProperty("missing").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal("Agency", report.GetProperty("times").GetProperty("checkInFrom").GetProperty("source").GetString());
        Assert.Equal("15:00", report.GetProperty("times").GetProperty("checkInFrom").GetProperty("value").GetString());
    }

    [PostgresFact]
    public async Task Update_CheckInTo_IsSavedAndReadBack()
    {
        var hostId = $"auth0|planner-cit-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var saved = await host.PutAsJsonAsync($"/api/properties/{property.Id}", new { checkInFrom = "15:00", checkInTo = "21:30" });
        var renamed = await host.PutAsJsonAsync($"/api/properties/{property.Id}", new { name = "Casa TEST rinominata" });

        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        Assert.True(renamed.IsSuccessStatusCode, await renamed.Content.ReadAsStringAsync());
        var read = await host.GetFromJsonAsync<JsonElement>($"/api/properties/{property.Id}");
        Assert.StartsWith("21:30", read.GetProperty("checkInTo").GetString());
    }

    [PostgresFact]
    public async Task Calendar_CarriesTheShortCodeAndTheGroups()
    {
        var hostId = $"auth0|planner-cal-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        await host.PostAsJsonAsync("/api/property-groups", new { name = "Mare", color = "#0055AA" });
        await host.PutAsJsonAsync($"/api/properties/{property.Id}/planner-identity", new { shortCode = "MR1", plannerName = "Mare 1" });
        var today = TimeProvider.System.TodayInRomeAsDateOnly();

        var calendar = await host.GetFromJsonAsync<JsonElement>(
            $"/api/calendar?from={today:yyyy-MM-dd}&to={today.AddDays(14):yyyy-MM-dd}");

        var row = calendar.GetProperty("properties").EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == property.Id);
        Assert.Equal("MR1", row.GetProperty("shortCode").GetString());
        Assert.Equal("Mare 1", row.GetProperty("plannerName").GetString());
        Assert.Equal("Mare", calendar.GetProperty("groups").EnumerateArray().Single().GetProperty("name").GetString());
    }
}
