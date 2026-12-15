using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.GuestPortal;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Unit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class SupplierGeographicDiscoveryTests(SupplierGeographicDiscoveryTests.Factory factory) : IClassFixture<SupplierGeographicDiscoveryTests.Factory>
{
    public class Factory : CasazenWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Features:GuestPortal"] = "true",
                ["Features:GuestPortalSupplierServices"] = "true",
                ["Features:SupplierCoverageAreas"] = "true",
            }));
        }
    }

    [Fact]
    public async Task MarketplaceAndGuestPortal_FindDeclaredCoverageAndOrderByProximityBeforeRanking()
    {
        var tuscany = await AddSupplier("toscana", regions: ["09"]);
        var lombardy = await AddSupplier("lombardia", regions: ["03"]);
        var milan = await AddSupplier("milano", radius: new(ComuneTestData.Milano, 20));
        var local = await AddSupplier("limbiate", comune: ComuneTestData.Limbiate);
        var property = await factory.SeedPropertyAsync();
        using var client = factory.CreateAuthenticatedClient(roles: "PropertyOwner");

        async Task Check(string code, string city, Guid[] expected, decimal latitude = 0, decimal longitude = 0)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var house = await db.Properties.SingleAsync(p => p.Id == property.Id);
            house.ComuneIstatCode = code;
            house.City = city;
            house.Latitude = latitude;
            house.Longitude = longitude;
            house.GuestPortalSetupJson = new GuestPortalSetup { RegionalSuppliers = true }.Write();
            await db.SaveChangesAsync();

            var marketplace = await client.GetFromJsonAsync<JsonElement>($"/api/suppliers?propertyId={property.Id}");
            Assert.Equal(expected, Ids(marketplace.GetProperty("items"), "orgId"));
            var account = await client.GetFromJsonAsync<JsonElement>("/api/suppliers?accountScope=true");
            Assert.Equal(expected, Ids(account.GetProperty("items"), "orgId"));

            var url = $"/api/properties/{property.Id}/guest-supplier-orders";
            var portal = await client.GetFromJsonAsync<JsonElement>($"{url}/marketplace");
            Assert.Equal(expected, Ids(portal.GetProperty("suppliers"), "orgId"));
            Assert.Equal(expected, Ids(portal.GetProperty("services"), "supplierOrgId"));
            var search = await client.GetFromJsonAsync<JsonElement>($"{url}/catalog?search=Servizio&origin=marketplace");
            Assert.Equal(expected, Ids(search, "orgId"));
        }

        await Check(ComuneTestData.Firenze, "Firenze", [tuscany]);
        await Check(ComuneTestData.Limbiate, "Limbiate", [local, milan, lombardy]);
        await Check(ComuneTestData.Como, "Como", [lombardy]);
        await Check(ComuneTestData.Seregno, "Seregno", [milan, lombardy], 45.6300m, 9.2000m);
    }

    private static Guid[] Ids(JsonElement rows, string id) =>
        rows.EnumerateArray().Select(row => row.GetProperty(id).GetGuid()).ToArray();

    private async Task<Guid> AddSupplier(string slug, string? comune = null, string[]? regions = null, SupplierRadiusArea? radius = null)
    {
        var (_, orgId) = await SupplierCatalogTestData.SeedSupplierAsync(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var profile = await db.SupplierProfiles.SingleAsync(p => p.OrgId == orgId);
        profile.ComuniJson = "[]";
        profile.ComuneIstatCodesJson = JsonSerializer.Serialize(comune is null ? Array.Empty<string>() : [comune]);
        profile.RegionIstatCodesJson = SupplierCoverageAreas.WriteRegions(regions ?? []);
        profile.RadiusAreasJson = SupplierCoverageAreas.WriteRadiusAreas(radius is null ? [] : [radius]);
        var fixedPrice = SupplierCatalogTestData.Row(orgId, slug);
        fixedPrice.PricesIncludeVat = true;
        var quote = SupplierCatalogTestData.Row(orgId, $"{slug}-quote");
        quote.RequiresQuote = true;
        db.SupplierServiceListings.AddRange(fixedPrice, quote);
        await db.SaveChangesAsync();
        return orgId;
    }
}
