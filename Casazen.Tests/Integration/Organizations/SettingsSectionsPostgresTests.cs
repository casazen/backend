using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Infrastructure.Organizations.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration;

public class SettingsSectionsPostgresTests(WorkspaceFeaturesFactory factory) : IClassFixture<WorkspaceFeaturesFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Sections_ListWhatTheCallerReaches_WithTheCodesToComplete_AndNoLongRent()
    {
        var hostId = $"auth0|sections-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        await factory.WithDbAsync(async db =>
        {
            var row = await db.Properties.IgnoreQueryFilters().SingleAsync(p => p.Id == property.Id);
            row.Country = "IT";
            row.CinCode = null;
            await db.SaveChangesAsync();
        });
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var response = await host.GetAsync("/api/settings/sections");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var sections = body.GetProperty("sections").EnumerateArray().ToList();
        Assert.NotEmpty(sections);
        Assert.Equal(sections.Count, sections.Select(s => s.GetProperty("key").GetString()).Distinct().Count());
        Assert.DoesNotContain(sections, s => s.GetProperty("state").GetString() == "Hidden");
        Assert.DoesNotContain(sections, s => s.GetProperty("key").GetString()!.Contains("long", StringComparison.Ordinal));
        var properties = Assert.Single(sections, s => s.GetProperty("key").GetString() == "properties");
        Assert.True(properties.GetProperty("canEdit").GetBoolean());
        var compliance = sections.SingleOrDefault(s => s.GetProperty("key").GetString() == "compliance");
        if (compliance.ValueKind == JsonValueKind.Object && compliance.GetProperty("state").GetString() == "Active")
            Assert.Contains(compliance.GetProperty("toComplete").EnumerateArray(), c => c.GetString() == SettingsSectionService.Cin);
    }

    [PostgresFact]
    public async Task Sections_AnAnonymousCaller_IsRefused()
    {
        using var anonymous = factory.CreateClient();

        var response = await anonymous.GetAsync("/api/settings/sections");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
