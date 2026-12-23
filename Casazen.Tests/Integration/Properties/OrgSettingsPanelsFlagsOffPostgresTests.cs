using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Tests.Integration.Postgres;
using Xunit;

namespace Casazen.Tests.Integration;

public class OrgSettingsPanelsFlagsOffPostgresTests(WorkspaceFeaturesFactory factory) : IClassFixture<WorkspaceFeaturesFactory>
{
    [PostgresFact]
    public async Task FlagsOff_TheNewEndpointsDoNotExistAndTheListIsUnchanged()
    {
        var hostId = $"auth0|panels-off-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, "PropertyOwner,PropertyManager");

        foreach (var url in new[] { "/api/orgs/me/property-defaults", "/api/booking-labels", $"/api/bookings/{Guid.NewGuid()}/labels", "/api/orgs/me/owner-portal" })
            Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync(url)).StatusCode);
        var bulk = await host.PostAsJsonAsync("/api/properties/bulk-settings/apply", new { propertyIds = new[] { property.Id }, field = "cleaningFee", value = "1" });
        Assert.Equal(HttpStatusCode.NotFound, bulk.StatusCode);

        var list = await host.GetFromJsonAsync<JsonElement>($"/api/bookings?labelId={Guid.NewGuid()}");
        Assert.DoesNotContain("\"labels\"", list.GetRawText(), StringComparison.Ordinal);
    }
}
