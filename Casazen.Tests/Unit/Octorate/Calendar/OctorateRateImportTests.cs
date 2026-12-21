using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public class OctorateRateImportTests
{
    private const string Product = "970341";

    private static readonly Guid OrgId = Guid.Parse("6b1e2d3c-6b5a-4978-8a1b-2c3d4e5f6a43");
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Monday = new(2026, 12, 7);
    private static readonly DateOnly Tuesday = new(2026, 12, 8);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private readonly string _database = $"rate-import-{Guid.NewGuid():N}";

    [Fact]
    public async Task FirstRead_IsOnlyRemembered()
    {
        var propertyId = await SeedAsync(managed: true);

        Assert.Equal(0, await ImportAsync(propertyId, Day(Monday, 150m, 3)));

        await using var db = NewDb();
        Assert.Empty(await db.PropertyDayRules.ToListAsync());
        Assert.NotNull((await db.OctorateListingMappings.SingleAsync()).OctorateRatesJson);
    }

    [Fact]
    public async Task APriceAndAMinimumStayChangedOnOctorate_BecomeTheRulesOfThoseNights()
    {
        var propertyId = await SeedAsync(managed: true);
        await ImportAsync(propertyId, Day(Monday, 97m, 1), Day(Tuesday, 97m, 1));

        Assert.Equal(2, await ImportAsync(propertyId, Day(Monday, 150m, 1), Day(Tuesday, 97m, 3)));

        await using var db = NewDb();
        var rules = await db.PropertyDayRules.OrderBy(r => r.StayDate).ToListAsync();
        Assert.Equal(2, rules.Count);
        Assert.Equal((Monday, 150m, (int?)null), (rules[0].StayDate, rules[0].Price, rules[0].MinNights));
        Assert.Equal((Tuesday, (decimal?)null, 3), (rules[1].StayDate, rules[1].Price, rules[1].MinNights));
        Assert.All(rules, rule => Assert.Equal(OctorateRateImport.ImportUserId, rule.UpdatedByUserId));
    }

    [Fact]
    public async Task AValueCasaZenSent_IsNeverTakenBack()
    {
        var propertyId = await SeedAsync(managed: true);
        await ImportAsync(propertyId, Day(Monday, 80m, 1));

        Assert.Equal(0, await ImportAsync(propertyId, Day(Monday, 97m, 1)));

        await using var db = NewDb();
        Assert.Empty(await db.PropertyDayRules.ToListAsync());
    }

    [Fact]
    public async Task AListingTheOwnerHadOnOctorate_IsNotRead()
    {
        var propertyId = await SeedAsync(managed: false);
        await ImportAsync(propertyId, Day(Monday, 97m, 1));

        Assert.Equal(0, await ImportAsync(propertyId, Day(Monday, 150m, 1)));

        await using var db = NewDb();
        Assert.Null((await db.OctorateListingMappings.SingleAsync()).OctorateRatesJson);
    }

    private static OctorateCalendarDay Day(DateOnly date, decimal price, int minStay) =>
        new(Product, date, 1, price, false, minStay, null, false, false);

    private async Task<int> ImportAsync(Guid propertyId, params OctorateCalendarDay[] days)
    {
        await using var db = NewDb();
        var pricing = new Mock<IPricingAdapterService>();
        pricing
            .Setup(p => p.GetAppliedNightlyPricesAsync(propertyId, It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<DateOnly, decimal>());
        var host = new Mock<IHostEnvironment>();
        host.SetupGet(h => h.EnvironmentName).Returns("Staging");
        var import = new OctorateRateImport(db, pricing.Object, host.Object, new FixedTimeProvider(Now), NullLogger<OctorateRateImport>.Instance);
        return await import.ImportAsync(OrgId, propertyId, Product, days, Ct);
    }

    private AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_database).Options, NullTenantContext.Instance);

    private async Task<Guid> SeedAsync(bool managed)
    {
        await using var db = NewDb();
        var property = new Property
        {
            OrgId = OrgId,
            OwnerId = "auth0|host",
            Name = "Florida Ascona",
            Address = "Via Collinetta 1",
            City = "Ascona",
            NightlyRate = 97m,
        };
        db.Properties.Add(property);
        var connection = new OctorateConnection { OrgId = OrgId, Environment = OctorateEnvironment.Test, Status = OctorateConnectionStatus.Connected };
        db.OctorateConnections.Add(connection);
        db.OctorateListingMappings.Add(new OctorateListingMapping
        {
            OrgId = OrgId,
            ConnectionId = connection.Id,
            OctorateAccommodationId = "432090",
            OctorateProductId = Product,
            PropertyId = property.Id,
            Status = OctorateMappingStatus.Confirmed,
        });
        if (managed)
        {
            db.OctoratePreparations.Add(new OctoratePreparation
            {
                OrgId = OrgId,
                PropertyId = property.Id,
                Environment = OctorateEnvironment.Test,
                Status = OctoratePreparationStatus.Ready,
                AccommodationId = "432090",
            });
        }

        await db.SaveChangesAsync();
        return property.Id;
    }
}
