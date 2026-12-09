using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Web.HostedServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.BackgroundJobs;

public class OwnerWithholdingDraftSeedHostedServiceTests
{
    [Fact]
    public async Task StartAsync_SeedsOnlyTheAgenciesWithOwnersAndAPropertyInItaly()
    {
        var italian = Guid.NewGuid();
        var swissOnly = Guid.NewGuid();
        var withoutOwners = Guid.NewGuid();
        var databaseName = $"OwnerWithholdingSeed_{Guid.NewGuid()}";
        await using (var db = NewDb(databaseName))
        {
            Seed(db, italian, "IT", withOwner: true);
            Seed(db, swissOnly, "CH", withOwner: true);
            Seed(db, withoutOwners, "IT", withOwner: false);
            await db.SaveChangesAsync();
        }

        var fiscal = new Mock<IOwnerFiscalProfileService>();
        var services = new ServiceCollection()
            .AddScoped(_ => NewDb(databaseName))
            .AddScoped(_ => fiscal.Object)
            .BuildServiceProvider();

        await new OwnerWithholdingDraftSeedHostedService(services, NullLogger<OwnerWithholdingDraftSeedHostedService>.Instance)
            .StartAsync(CancellationToken.None);

        fiscal.Verify(f => f.EnsureItalianShortLetDraftAsync(italian, It.IsAny<CancellationToken>()), Times.Once);
        fiscal.Verify(f => f.EnsureItalianShortLetDraftAsync(It.Is<Guid>(id => id != italian), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static AppDbContext NewDb(string name) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options, NullTenantContext.Instance);

    private static void Seed(AppDbContext db, Guid orgId, string country, bool withOwner)
    {
        db.Orgs.Add(new OrgEntity { Id = orgId, Name = "TEST Agenzia", Slug = $"seed-{orgId:N}"[..20], ContactEmail = "agenzia@example.com" });
        db.Properties.Add(new Property
        {
            OrgId = orgId,
            OwnerId = "auth0|agenzia",
            Name = "TEST Casa",
            Address = "Via 1",
            City = country == "CH" ? "Lugano" : "Como",
            Country = country,
            Currency = country == "CH" ? "CHF" : "EUR",
        });
        if (withOwner)
            db.PropertyOwners.Add(new PropertyOwner { OrgId = orgId, FirstName = "TEST", LastName = "Proprietario", Email = $"{Guid.NewGuid():N}@example.com" });
    }
}
