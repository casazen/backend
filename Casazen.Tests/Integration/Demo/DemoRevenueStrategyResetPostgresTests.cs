using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Pricing.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Demo;

public class DemoRevenueStrategyResetPostgresTests : IAsyncLifetime
{
    private PostgresTestDatabase? _database;

    public async Task InitializeAsync() => _database = await PostgresTestDatabase.CreateMigratedAsync("demorevenuereset");

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    [PostgresFact]
    public async Task Reset_MakesTheStrategyAgain_AndKeepsWhatThePersonAdded()
    {
        var (org, owner) = await new OrgInvitationTestKit(() => _database!.CreateContext()).SeedOwnerOrgAsync();
        await SeedHouseAsync(org.Id, owner.Id, "villa-lago");
        await SeedHouseAsync(org.Id, owner.Id, "casa-trastevere");
        await using (var db = NewDb())
            await Service(db).SeedRevenueStrategyAsync(org.Id, owner.Id, CancellationToken.None);
        await using (var db = NewDb())
        {
            db.RevenuePeriods.Add(new RevenuePeriod { OrgId = org.Id, Name = "Mio periodo", FromDate = new DateOnly(2027, 1, 1), ToDate = new DateOnly(2027, 1, 2) });
            await db.SaveChangesAsync();
        }

        await using (var db = NewDb())
        {
            Assert.Equal((70, 20), await db.OrgRevenueStrategies.IgnoreQueryFilters().Where(s => s.OrgId == org.Id).Select(s => new ValueTuple<int?, int?>(s.TargetOccupancyPercent, s.MaxDropPercent)).SingleAsync());
            Assert.Equal([110m, 120m], await db.PropertyRevenueLimits.IgnoreQueryFilters().Where(l => l.OrgId == org.Id).OrderBy(l => l.PriceFloor).Select(l => l.PriceFloor!.Value).ToListAsync());
            Assert.Equal(2, await db.RevenuePeriodProperties.IgnoreQueryFilters().CountAsync(l => l.OrgId == org.Id));
            Assert.Equal(6, await db.TestDataMarkers.IgnoreQueryFilters().CountAsync(m => m.OrgId == org.Id && m.EntityType != TestDataEntities.Property));
            await Service(db).RemoveShowcaseRevenueStrategyAsync(org.Id, CancellationToken.None);
        }

        await using (var db = NewDb())
        {
            Assert.False(await db.OrgRevenueStrategies.IgnoreQueryFilters().AnyAsync(s => s.OrgId == org.Id));
            Assert.False(await db.PropertyRevenueLimits.IgnoreQueryFilters().AnyAsync(l => l.OrgId == org.Id));
            Assert.Equal(["Mio periodo"], await db.RevenuePeriods.IgnoreQueryFilters().Where(p => p.OrgId == org.Id).Select(p => p.Name).ToListAsync());
            Assert.False(await db.TestDataMarkers.IgnoreQueryFilters().AnyAsync(m => m.OrgId == org.Id && m.EntityType != TestDataEntities.Property));
        }
    }

    [PostgresFact]
    public async Task Reset_OrganizationWithItsOwnStrategy_LeavesItAsItIs()
    {
        var (org, owner) = await new OrgInvitationTestKit(() => _database!.CreateContext()).SeedOwnerOrgAsync();
        await using (var db = NewDb())
        {
            db.OrgRevenueStrategies.Add(new OrgRevenueStrategy { OrgId = org.Id, MaxDropPercent = 5 });
            await db.SaveChangesAsync();
        }

        await using (var db = NewDb())
        {
            await Service(db).RemoveShowcaseRevenueStrategyAsync(org.Id, CancellationToken.None);
            await Service(db).SeedRevenueStrategyAsync(org.Id, owner.Id, CancellationToken.None);
        }

        await using (var db = NewDb())
        {
            Assert.Equal(5, await db.OrgRevenueStrategies.IgnoreQueryFilters().Where(s => s.OrgId == org.Id).Select(s => s.MaxDropPercent).SingleAsync());
            Assert.False(await db.RevenuePeriods.IgnoreQueryFilters().AnyAsync(p => p.OrgId == org.Id));
        }
    }

    private async Task SeedHouseAsync(Guid orgId, string ownerId, string key)
    {
        await using var db = NewDb();
        var house = new Property
        {
            OrgId = orgId,
            OwnerId = ownerId,
            Name = $"{key} TEST",
            Slug = $"{key}-{Guid.NewGuid():N}",
            Address = $"Via di Prova {key}",
            City = "Como",
            PostalCode = "22100",
            RentalMode = RentalMode.Short,
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 2,
            NightlyRate = 100m,
            IsActive = true,
        };
        db.Properties.Add(house);
        db.TestDataMarkers.Add(new TestDataMarker
        {
            OrgId = orgId,
            EntityType = TestDataEntities.Property,
            EntityId = house.Id,
            Origin = TestDataOrigins.Showcase,
            TemplateKey = key,
        });
        await db.SaveChangesAsync();
    }

    private AppDbContext NewDb() => new(_database!.CreateOptions(), tenantContext: null, TestDataProtection.Shared);

    private static DemoEnvironmentService Service(AppDbContext db) => new(
        db,
        Mock.Of<IFileStorage>(),
        Mock.Of<IPropertyComplianceStatusService>(),
        Options.Create(new ComplianceOptions()),
        Mock.Of<IDemoEnvironmentGate>(),
        NullLogger<DemoEnvironmentService>.Instance,
        TimeProvider.System,
        Mock.Of<IServiceScopeFactory>(),
        Mock.Of<ICrmContactIndex>(),
        Mock.Of<IFeatureFlags>(),
        Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Development));
}
