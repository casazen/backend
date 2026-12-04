using System.Net;
using System.Net.Http.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class ProvisionedApartmentsFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Octorate:MasterOrganizationId"] = "00000000-0000-4000-8000-000000000002",
            ["Octorate:BillingNetworkName"] = "test-billing",
            ["Octorate:ApiBaseUrl"] = "https://provider.example.test/connect",
            ["Octorate:ClientId"] = "test-client",
            ["Octorate:ClientSecret"] = "test-only",
        }));
        builder.ConfigureServices(services =>
        {
            foreach (var name in new[] { OctorateTokenService.HttpClientName, nameof(IOctorateApiClient) })
                services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new Provider());
        });
    }

    private sealed class Provider : HttpMessageHandler
    {
        private int _roomCheckPosts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/identity/apilogin", StringComparison.Ordinal))
                return Json(new { access_token = "partner", expires_in = 7200 });
            if (request.Method == HttpMethod.Post && path.EndsWith("/identity/refresh", StringComparison.Ordinal))
            {
                var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
                var grant = form["refresh_token"].ToString();
                Assert.Contains(grant, new[] { "created-101", "created-202", "created-303" });
                return Json(new { access_token = grant.Replace("created-", "access-"), expires_in = 7200 });
            }

            if (request.Method == HttpMethod.Post && path == "/connect/rest/v3/roomrates/404")
            {
                Assert.Equal(1, Interlocked.Increment(ref _roomCheckPosts));
                Assert.Equal("access-404", request.Headers.Authorization?.Parameter);
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = JsonContent.Create(new { type = "ApiQuotaException", message = "Daily quota exhausted" }),
                };
                response.Headers.Add("request-id", "19b86eaf-ead9-4ad4-8e53-59ba05980441");
                return response;
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            if (path == "/connect/rest/v1/api/configuration")
            {
                Assert.Equal("partner", request.Headers.Authorization?.Parameter);
                return Json(new { environment = "SANDBOX", permissions = new { license = "READONLY" } });
            }
            var id = uri.Segments[^1];
            Assert.Contains(id, new[] { "101", "202", "303" });
            Assert.Equal($"access-{id}", request.Headers.Authorization?.Parameter);
            if (path == $"/connect/rest/v3/roomrates/{id}")
                return Json(new[] { new { id = $"room-{id}", name = "Apartment" } });
            Assert.Equal($"/connect/rest/v1/accommodation/{id}", path);
            if (string.IsNullOrEmpty(uri.Query))
                return Json(new { id });
            return id == "303" ? Json(new { id, license = new { channelManager = "FREE", roomsLimit = 0 } }) :
                Json(new { id, license = new { channelManager = "PRO", roomsLimit = 1 } });
        }

        private static HttpResponseMessage Json(object value) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}

public sealed class OctorateProvisionedApartmentsTests(ProvisionedApartmentsFactory factory) : IClassFixture<ProvisionedApartmentsFactory>
{
    [Fact]
    public async Task UnpublishedRoomSendsOnePostAndReportsItsOwnStatusAndRequestId()
    {
        var property = await factory.SeedPropertyAsync("auth0|room-verification");
        using var services = factory.Services.CreateScope();
        var db = services.ServiceProvider.GetRequiredService<AppDbContext>();
        db.OctoratePreparations.Add(new OctoratePreparation
        {
            OrgId = property.OrgId,
            PropertyId = property.Id,
            BatchId = Guid.NewGuid(),
            Environment = OctorateEnvironment.Test,
            Status = OctoratePreparationStatus.NeedsReview,
            AccommodationId = "404",
            EncryptedRefreshToken = "created-404",
            EncryptedAccessToken = "access-404",
            TokenExpiresAt = new DateTime(2045, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        });
        await db.SaveChangesAsync();
        using var scope = services.ServiceProvider.GetRequiredService<IOctorateOrgScope>().UsePreparation(property.OrgId, "404");
        var client = Assert.IsType<OctorateApiClient>(services.ServiceProvider.GetRequiredService<IOctorateApiClient>());
        var result = await client.CreateUnpublishedRoomForVerificationAsync("404", new OctorateRoomCreate
        {
            Name = "Sample",
            Adults = 2,
            RateNames = new Dictionary<string, string> { ["IT"] = "Sample" },
        }, default);
        Assert.Equal(429, result.StatusCode);
        Assert.Equal("ApiQuotaException", result.ErrorType);
        Assert.Equal("19b86eaf-ead9-4ad4-8e53-59ba05980441", result.RequestId);
        Assert.Null(result.ProductId);
    }

    [Fact]
    public async Task ScheduledVerificationReadsAllApartmentsAndEnablesOnlyThoseWithAnActiveLicense()
    {
        var first = await factory.SeedPropertyAsync("auth0|provisioning-owner");
        var second = await factory.SeedPropertyAsync("auth0|provisioning-owner");
        var third = await factory.SeedPropertyAsync("auth0|provisioning-owner");
        var batch = Guid.NewGuid();
        using (var seed = factory.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var (property, id) in new[] { (first, "101"), (second, "202"), (third, "303") })
            {
                var published = await db.Properties.IgnoreQueryFilters().SingleAsync(p => p.Id == property.Id);
                published.PublishedOnSite = true;
                db.OctoratePreparations.Add(new OctoratePreparation
                {
                    OrgId = property.OrgId,
                    PropertyId = property.Id,
                    Environment = OctorateEnvironment.Test,
                    BatchId = batch,
                    Status = OctoratePreparationStatus.WaitingForLicense,
                    AccommodationId = id,
                    EncryptedRefreshToken = $"created-{id}",
                    UpdatedAt = DateTime.UtcNow.AddHours(-1),
                });
            }
            await db.SaveChangesAsync();
        }

        using (var execution = factory.Services.CreateScope())
            await execution.ServiceProvider.GetRequiredService<OctoratePreparationService>().VerifyPendingAsync(default);

        using var check = factory.Services.CreateScope();
        var database = check.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await database.OctoratePreparations.IgnoreQueryFilters().Where(r => r.BatchId == batch).ToListAsync();
        Assert.Equal(3, rows.Count);
        Assert.All(rows.Where(row => row.AccommodationId != "303"), row => Assert.Equal(OctoratePreparationStatus.Ready, row.Status));
        var free = Assert.Single(rows, row => row.AccommodationId == "303");
        Assert.Equal(OctoratePreparationStatus.WaitingForLicense, free.Status);
        Assert.NotNull(free.AccommodationVerifiedAt);
        Assert.Equal("FREE", free.VerifiedLicenseTier);
        Assert.Equal("READONLY", free.LicenseApiPermission);
        Assert.Equal(0, free.VerifiedRoomsLimit);
        Assert.Equal(1, free.InventoryRoomCount);
        var mappings = await database.OctorateListingMappings.IgnoreQueryFilters().Where(m => m.OrgId == first.OrgId).ToListAsync();
        Assert.Equal(2, mappings.Count);
        foreach (var mapping in mappings)
        {
            Assert.Equal(OctorateMappingStatus.Confirmed, mapping.Status);
            Assert.Equal($"room-{mapping.OctorateAccommodationId}", mapping.OctorateProductId);
        }
        using var tenant = check.ServiceProvider.GetRequiredService<IOctorateOrgScope>().Use(first.OrgId);
        var client = check.ServiceProvider.GetRequiredService<IOctorateApiClient>();
        var inventory = await client.GetPropertiesAsync(default);
        Assert.Equal(new[] { "101", "202" }, inventory.Select(p => p.Id).Order());
    }
}
