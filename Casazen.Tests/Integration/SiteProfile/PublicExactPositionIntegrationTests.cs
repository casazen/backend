using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using PlanTierEnum = Casazen.Core.Entities.Enums.PlanTier;

namespace Casazen.Tests.Integration;

public class PublicExactPositionEnabledFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:PublicExactPosition"] = "true" }));
    }
}

public class PublicExactPositionIntegrationTests(PublicExactPositionEnabledFactory factory) : IClassFixture<PublicExactPositionEnabledFactory>
{
    private const decimal ExactLatitude = 45.813712m;
    private const decimal ExactLongitude = 9.082245m;

    [Fact]
    public async Task PropertyPage_FlagOn_GivesThePinWhereTheHostPutIt_WhileListsAndSearchStayRounded()
    {
        var city = $"Pin{Guid.NewGuid():N}"[..12];
        var (org, property) = await SeedAsync(ExactLatitude, ExactLongitude, city, comuneIstatCode: null);
        using var client = factory.CreateClient();

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/public/orgs/{org.Slug}/properties/{property.Slug}");
        var byId = await client.GetFromJsonAsync<JsonElement>($"/api/properties/{property.Id}/public");
        var list = await client.GetStringAsync($"/api/public/orgs/{org.Slug}/properties");
        var search = await client.GetStringAsync($"/api/properties/search?city={city}");

        foreach (var page in new[] { detail, byId })
        {
            var pin = page.GetProperty("exactPosition");
            Assert.Equal(ExactLatitude, pin.GetProperty("latitude").GetDecimal());
            Assert.Equal(ExactLongitude, pin.GetProperty("longitude").GetDecimal());
            Assert.Equal(45.81m, page.GetProperty("latitude").GetDecimal());
            Assert.Equal(9.08m, page.GetProperty("longitude").GetDecimal());
        }

        Assert.Contains(property.Name, search);
        foreach (var body in new[] { list, search })
        {
            Assert.DoesNotContain("45.813712", body);
            Assert.DoesNotContain("9.082245", body);
        }
    }

    [Fact]
    public async Task PropertyPage_FlagOn_HostGaveNoPosition_HasNoPinAndTheMapKeepsTheCentreOfTheComune()
    {
        var (org, property) = await SeedAsync(0m, 0m, "Como", comuneIstatCode: "013075");
        using var client = factory.CreateClient();

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/public/orgs/{org.Slug}/properties/{property.Slug}");

        Assert.Equal(JsonValueKind.Null, detail.GetProperty("exactPosition").ValueKind);
        Assert.Equal(45.81m, detail.GetProperty("latitude").GetDecimal());
        Assert.Equal(9.09m, detail.GetProperty("longitude").GetDecimal());
    }

    [Fact]
    public async Task PropertyPage_FlagOff_HasNoPin()
    {
        var (org, property) = await SeedAsync(ExactLatitude, ExactLongitude, "Como", comuneIstatCode: "013075");
        await using var off = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:PublicExactPosition"] = "false" })));
        using var client = off.CreateClient();

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/public/orgs/{org.Slug}/properties/{property.Slug}");
        var byId = await client.GetStringAsync($"/api/properties/{property.Id}/public");

        Assert.Equal(JsonValueKind.Null, detail.GetProperty("exactPosition").ValueKind);
        Assert.DoesNotContain("45.813712", byId);
    }

    private async Task<(OrgEntity Org, Property Property)> SeedAsync(
        decimal latitude, decimal longitude, string city, string? comuneIstatCode)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var org = new OrgEntity
        {
            Name = "Pin Org",
            Slug = $"pin-{Guid.NewGuid():N}",
            DisplayName = "Pin Org",
            ContactEmail = "pin@example.com",
            PlanTier = PlanTierEnum.Pro,
            SubscriptionId = $"sub_{Guid.NewGuid():N}",
            SubscriptionStatus = SubscriptionStatus.Active,
            IsActive = true,
        };
        db.Orgs.Add(org);

        var property = new Property
        {
            OwnerId = $"auth0|owner-{Guid.NewGuid():N}",
            OrgId = org.Id,
            Name = $"Casa Pin {Guid.NewGuid():N}",
            Slug = $"casa-{Guid.NewGuid():N}",
            Description = "Integration test property",
            Address = $"Via Test {Guid.NewGuid():N}",
            City = city,
            PostalCode = "22100",
            ComuneIstatCode = comuneIstatCode,
            Latitude = latitude,
            Longitude = longitude,
            Bedrooms = 2,
            Bathrooms = 1,
            MaxGuests = 4,
            NightlyRate = 150m,
            CleaningFee = 50m,
            CinCode = "IT013075C2ABCDEFGH",
            IsActive = true,
            ComplianceStatus = PropertyComplianceStatus.Active,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.Properties.Add(property);
        await db.SaveChangesAsync();
        return (org, property);
    }
}
