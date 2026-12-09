using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class StaffConsentConnectorFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Features:OctorateConnector"] = "true",
                ["Octorate:MasterOrganizationId"] = "00000000-0000-4000-8000-000000000002",
                ["Octorate:ApiBaseUrl"] = "https://provider.example.test/connect",
                ["Octorate:AuthorizationEndpoint"] = "https://provider.example.test/consent",
                ["Octorate:RedirectUri"] = "https://casazen.example.test/app/short-rent/integrations/octorate",
                ["Octorate:ClientId"] = "test-client",
                ["Octorate:ClientSecret"] = "test-only",
            }));
        builder.ConfigureServices(services => services.AddHttpClient(OctorateManagedConsentService.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new ConsentProvider()));
    }

    private sealed class ConsentProvider : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/connect/rest/v1/identity/token")
                return Json(new { access_token = "agency-test-access", expires_in = 7200 });

            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("agency-test-access", request.Headers.Authorization?.Parameter);
            return path switch
            {
                "/connect/rest/v1/api/configuration" => Json(new { environment = "SANDBOX" }),
                "/connect/rest/v1/accommodation/101" => Json(new { id = "101" }),
                _ => throw new InvalidOperationException("Unexpected provider request in agency consent"),
            };
        }

        private static Task<HttpResponseMessage> Json(object value) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(value) });
    }
}

public sealed class OctorateStaffConsentAuthorizationTests(StaffConsentConnectorFactory enabled, CasazenWebApplicationFactory disabled)
    : IClassFixture<StaffConsentConnectorFactory>, IClassFixture<CasazenWebApplicationFactory>
{
    [Fact]
    public async Task AdminInAnotherOrganizationCanAuthorizeExistingAgencyPropertyWithoutChangingTheirOwnConnection()
    {
        const string adminUser = "auth0|consent-distinct-admin";
        var staffOrg = await enabled.SeedOrgForOwnerAsync(adminUser);
        var property = await enabled.SeedPropertyAsync("auth0|consent-property-owner");
        Assert.NotEqual(staffOrg.Id, property.OrgId);
        using (var seed = enabled.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            db.OctoratePreparations.Add(new OctoratePreparation
            {
                OrgId = property.OrgId,
                PropertyId = property.Id,
                BatchId = Guid.NewGuid(),
                Environment = OctorateEnvironment.Test,
                AccommodationId = "101",
                Status = OctoratePreparationStatus.WaitingForLicense,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        using var admin = enabled.CreateAuthenticatedClient(adminUser, "Admin");
        var route = $"/api/admin/octorate-preparation/organizations/{property.OrgId}/consent";
        using var start = await admin.PostAsync($"{route}/start", null);
        start.EnsureSuccessStatusCode();
        var body = await start.Content.ReadFromJsonAsync<JsonElement>();
        var url = new Uri(body.GetProperty("authorizationUrl").GetString()!);
        var state = QueryHelpers.ParseQuery(url.Query)["state"].ToString();
        using var complete = await admin.PostAsJsonAsync($"{route}/complete", new { state, code = "issued-to-staff" });
        complete.EnsureSuccessStatusCode();
        var result = await complete.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, result.GetProperty("verifiedCount").GetInt32());

        using var read = enabled.Services.CreateScope();
        var database = read.ServiceProvider.GetRequiredService<AppDbContext>();
        var installed = await database.OctorateConnections.IgnoreQueryFilters().SingleAsync(c => c.OrgId == property.OrgId);
        Assert.True(installed.HasManagedConsent && installed.UsesMasterAccount);
        Assert.False(await database.OctorateConnections.IgnoreQueryFilters().AnyAsync(c => c.OrgId == staffOrg.Id));
    }

    [Theory]
    [InlineData("start")]
    [InlineData("complete")]
    public async Task ManagedConsentRequiresPlatformAdminAndAnEnabledConnector(string operation)
    {
        var route = $"/api/admin/octorate-preparation/organizations/{Guid.NewGuid():D}/consent/{operation}";
        var input = new { code = "test-code", state = "test-state" };

        using var anonymous = enabled.CreateClient();
        using var unsignedResponse = await anonymous.PostAsJsonAsync(route, input);
        Assert.Equal(HttpStatusCode.Unauthorized, unsignedResponse.StatusCode);

        using var owner = enabled.CreateAuthenticatedClient("auth0|consent-org-owner", "PropertyOwner");
        using var ownerResponse = await owner.PostAsJsonAsync(route, input);
        Assert.Equal(HttpStatusCode.Forbidden, ownerResponse.StatusCode);

        using var admin = disabled.CreateAuthenticatedClient("auth0|consent-platform-admin", "Admin");
        using var disabledResponse = await admin.PostAsJsonAsync(route, input);
        Assert.Equal(HttpStatusCode.NotFound, disabledResponse.StatusCode);
    }
}
