using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class OctorateRoomCreationCheckFactory : CasazenWebApplicationFactory
{
    public ConcurrentDictionary<string, int> Posts { get; } = new();
    public ConcurrentDictionary<string, int> InventoryReads { get; } = new();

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
                services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new Provider(this));
        });
    }

    private sealed class Provider(OctorateRoomCreationCheckFactory factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/identity/apilogin", StringComparison.Ordinal))
                return Json(new { access_token = "partner", expires_in = 7200 });
            if (uri.AbsolutePath.EndsWith("/api/configuration", StringComparison.Ordinal))
            {
                Assert.Equal("partner", request.Headers.Authorization?.Parameter);
                return Json(new { environment = "SANDBOX", permissions = new { rooms = "READWRITE", license = "NONE" } });
            }
            var id = uri.Segments[^1];
            Assert.Equal($"grant-{id}", request.Headers.Authorization?.Parameter);
            if (uri.AbsolutePath.EndsWith($"/accommodation/{id}", StringComparison.Ordinal))
                return Json(new { id, name = "Pricing Integration Property", license = new { channelManager = "ENTERPRISE", roomsLimit = 0 } });
            Assert.EndsWith($"/roomrates/{id}", uri.AbsolutePath);
            if (request.Method == HttpMethod.Post)
            {
                factory.Posts.AddOrUpdate(id, 1, (_, value) => value + 1);
                if (id == "702")
                    throw new HttpRequestException("Lost the response after delivery");
                return Json(new { type = "ApiSecurityException", message = "room limit" }, HttpStatusCode.Forbidden);
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            factory.InventoryReads.AddOrUpdate(id, 1, (_, value) => value + 1);
            return id == "702" && factory.Posts.ContainsKey(id) ? Json(new[] { new { id = "944", name = "Pricing Integration Property" } }) : Json(Array.Empty<object>());
        }

        private static Task<HttpResponseMessage> Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = JsonContent.Create(value) });
    }
}

public sealed class OctorateRoomCreationCheckTests(OctorateRoomCreationCheckFactory factory) : IClassFixture<OctorateRoomCreationCheckFactory>
{
    [Theory]
    [InlineData("701", "NoRoomObserved", 403, 0, null)]
    [InlineData("702", "RoomObserved", null, 1, "944")]
    public async Task SingleTargetIsReadAfterARejectedOrUnacknowledgedWrite(string id, string outcome, int? status, int count, string? observedId)
    {
        var property = await factory.SeedPropertyAsync($"auth0|room-check-{id}");
        var preparationId = Guid.NewGuid();
        using (var seed = factory.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = seed.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
            var published = await db.Properties.IgnoreQueryFilters().SingleAsync(p => p.Id == property.Id);
            published.PublishedOnSite = true;
            db.OctoratePreparations.Add(new OctoratePreparation
            {
                Id = preparationId,
                BatchId = Guid.NewGuid(),
                OrgId = property.OrgId,
                PropertyId = property.Id,
                Environment = OctorateEnvironment.Test,
                Status = OctoratePreparationStatus.WaitingForLicense,
                AccommodationId = id,
                AccommodationVerifiedAt = now,
                VerifiedLicenseTier = "ENTERPRISE",
                VerifiedRoomsLimit = 0,
                InventoryRoomCount = 0,
                ErrorCode = "octorate_preparation_license_inactive",
                EncryptedRefreshToken = "test-grant",
                EncryptedAccessToken = $"grant-{id}",
                TokenExpiresAt = now.AddHours(2),
                UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { [OctorateRoomCreationCheck.PreparationSetting] = preparationId.ToString() }).Build();
        async Task<OctorateRoomCreationCheckResult> Run(Guid requested)
        {
            using var execution = factory.Services.CreateScope();
            var provider = execution.ServiceProvider;
            var job = ActivatorUtilities.CreateInstance<OctorateRoomCreationCheck>(provider, config, (OctorateApiClient)provider.GetRequiredService<IOctorateApiClient>());
            return await job.RunAsync(requested, CancellationToken.None);
        }

        Assert.Equal("NotEnabledForPreparation", (await Run(Guid.NewGuid())).Outcome);
        var result = await Run(preparationId);
        Assert.Equal("READWRITE", result.PartnerRoomsPermission);
        Assert.Equal((outcome, 0, count, status, observedId), (result.Outcome, result.RoomsBefore, result.RoomsAfter, result.PostStatusCode, result.ObservedProductId));
        var duplicate = await Run(preparationId);
        Assert.Equal("AlreadyAttempted", duplicate.Outcome);
        Assert.Equal(result.AttemptedAt, duplicate.AttemptedAt);
        Assert.Equal(1, factory.Posts[id]);
        Assert.Equal(2, factory.InventoryReads[id]);
        using var check = factory.Services.CreateScope();
        var database = check.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await database.OctorateListingMappings.IgnoreQueryFilters().AnyAsync(m => m.PropertyId == property.Id));
    }
}
