using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class TouristTaxInUsePostgresTests(CasazenWebApplicationFactory factory) : IClassFixture<CasazenWebApplicationFactory>
{
    private const string WithRates = "990901";

    private const string WithoutRates = "990902";

    [PostgresFact]
    public async Task InUse_ListsTheComuniOfTheOrgWithTheRatesOfToday()
    {
        var hostId = $"auth0|tax-in-use-{Guid.NewGuid():N}";
        var otherId = $"auth0|tax-in-use-other-{Guid.NewGuid():N}";
        await PlaceAsync(await factory.SeedPropertyAsync(hostId), "Borgo TEST", WithRates);
        await PlaceAsync(await factory.SeedPropertyAsync(hostId), "Borgo TEST", WithRates);
        await PlaceAsync(await factory.SeedPropertyAsync(hostId), "Contrada TEST", WithoutRates);
        await PlaceAsync(await factory.SeedPropertyAsync(hostId), "Affitto Lungo TEST", "990903", RentalMode.Long);
        await PlaceAsync(await factory.SeedPropertyAsync(otherId), "Altrove TEST", "990904");
        await SeedRatesAsync();
        using var host = factory.CreateAuthenticatedClient(hostId, "PropertyOwner,PropertyManager");

        var comuni = (await host.GetFromJsonAsync<JsonElement>("/api/tourist-tax/in-use")).GetProperty("comuni").EnumerateArray().ToList();

        Assert.Equal(["Borgo TEST", "Contrada TEST"], comuni.Select(c => c.GetProperty("city").GetString()));
        Assert.Equal((WithRates, "IT", 2), (comuni[0].GetProperty("istatCode").GetString(), comuni[0].GetProperty("country").GetString(), comuni[0].GetProperty("propertyCount").GetInt32()));
        var rate = Assert.Single(comuni[0].GetProperty("rates").EnumerateArray());
        Assert.Equal(3.5m, rate.GetProperty("ratePerPersonPerNight").GetDecimal());
        Assert.Empty(comuni[1].GetProperty("rates").EnumerateArray());

        var collectors = comuni[0].GetProperty("collectors").EnumerateArray()
            .ToDictionary(c => c.GetProperty("channel").GetString()!, c => c.GetProperty("collector").GetString());
        Assert.Equal(["Airbnb", "BookingCom", "Direct"], collectors.Keys);
        Assert.Equal("Channel", collectors["Airbnb"]);
        Assert.Null(collectors["BookingCom"]);
        Assert.Equal("Host", collectors["Direct"]);
    }

    private async Task PlaceAsync(Property property, string city, string istatCode, RentalMode mode = RentalMode.Short)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Properties
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(p => p.Id == property.Id)
            .ExecuteUpdateAsync(set => set
                .SetProperty(p => p.City, city)
                .SetProperty(p => p.ComuneIstatCode, istatCode)
                .SetProperty(p => p.RentalMode, mode));
    }

    private async Task SeedRatesAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var today = DateTime.SpecifyKind(TimeProvider.System.TodayInRome(), DateTimeKind.Utc);
        db.TouristTaxRates.AddRange(
            Rate(3.5m, today.AddYears(-1), null),
            Rate(2m, today.AddYears(-3), today.AddYears(-1).AddDays(-1)),
            Rate(9m, today.AddYears(1), null));
        db.TouristTaxChannelRules.Add(new TouristTaxChannelRule
        {
            Channel = BookingSource.Airbnb,
            IstatCode = WithRates,
            Collector = TouristTaxCollector.Channel,
            SourceUrl = "https://example.com/accordo-test",
            VerifiedAt = today,
        });
        await db.SaveChangesAsync();
    }

    private static TouristTaxRate Rate(decimal amount, DateTime from, DateTime? to) => new()
    {
        City = "Borgo TEST",
        IstatCode = WithRates,
        RegionCode = "TEST",
        RatePerPersonPerNight = amount,
        EffectiveFrom = from,
        EffectiveTo = to,
    };
}
