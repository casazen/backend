using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration;

public class LongRentInternalPostgresTests(WorkspaceFeaturesFactory factory) : IClassFixture<WorkspaceFeaturesFactory>
{
    [PostgresFact]
    public async Task Staff_MarksAnOrgAsInternal_AndNobodyElseCan()
    {
        var hostId = $"auth0|long-internal-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        using var staff = factory.CreateAuthenticatedClient($"auth0|staff-{Guid.NewGuid():N}", "Admin");
        using var host = factory.CreateAuthenticatedClient(hostId, "PropertyOwner,PropertyManager");
        var url = $"/api/admin/orgs/{property.OrgId}/long-rent-internal";

        var refused = await host.PutAsJsonAsync(url, new { enabled = true });
        var set = await staff.PutAsJsonAsync(url, new { enabled = true });
        var missing = await staff.PutAsJsonAsync($"/api/admin/orgs/{Guid.NewGuid()}/long-rent-internal", new { enabled = true });

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        var body = await set.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(property.OrgId, body.GetProperty("orgId").GetGuid());
        Assert.True(body.GetProperty("longRentInternal").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        await factory.WithDbAsync(async db =>
            Assert.True((await db.Orgs.IgnoreQueryFilters().SingleAsync(o => o.Id == property.OrgId)).LongRentInternal));
    }
}
