using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class InstitutionalSenderSettingsTests : IClassFixture<InstitutionalSenderSettingsTests.Factory>
{
    public sealed class Factory : CasazenWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Features:InstitutionalSenderSettings"] = "true"
            }));
        }
    }

    private readonly Factory _factory;

    public InstitutionalSenderSettingsTests(Factory factory) => _factory = factory;

    [PostgresFact]
    public async Task AdminSwitch_ProtectsOtherOrganizationsAndInFlightSends_ThenPersistsTheChoice()
    {
        var owner = $"auth0|sender-test-{Guid.NewGuid():N}";
        var outsider = $"auth0|sender-other-{Guid.NewGuid():N}";
        var property = await _factory.SeedPropertyAsync(owner);
        await _factory.SeedOrgForOwnerAsync(outsider);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Add(new PropertyComplianceSender
        {
            OrgId = property.OrgId,
            PropertyId = property.Id,
            AlloggiatiSender = ComplianceSenderType.Manual,
            IstatSender = ComplianceSenderType.Manual,
            DirectIstatFrom = new DateOnly(2026, 11, 6),
            LastChangedByUserId = owner
        });
        await db.SaveChangesAsync();

        var path = $"/api/properties/{property.Id}/sender";
        var request = new { sender = "Manual", confirmed = true, expectedSenders = new { alloggiati = "Manual", istat = "CasaZen" } };
        using var other = _factory.CreateAuthenticatedClient(outsider, "PropertyOwner");
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsJsonAsync(path + "/settings", request)).StatusCode);

        using var client = _factory.CreateAuthenticatedClient(owner, "PropertyOwner");
        await using (var sending = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(db,
            PostgresAdvisoryLocks.Scope.InstitutionalSenderCutover, property.Id.ToString("N"), default, shared: true))
        {
            Assert.NotNull(sending);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path + "/settings", request)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PutAsJsonAsync(path + "/settings",
            new { sender = "ChannelManager", confirmed = true, request.expectedSenders })).StatusCode);
        var before = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("CasaZen", before.GetProperty("istatSender").GetString());

        var saved = await client.PutAsJsonAsync(path + "/settings", request);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(path + "/settings", request)).StatusCode);
        var after = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("Manual", after.GetProperty("sender").GetString());
        Assert.Equal("Manual", after.GetProperty("istatSender").GetString());
        var routes = await client.GetFromJsonAsync<JsonElement>($"/api/properties/{property.Id}/institutional-routes");
        Assert.Equal(JsonValueKind.Null, routes.GetProperty("effectiveFrom").GetProperty("istat").ValueKind);
    }
}
