using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Http;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class SupplierServiceCurrencyTests
{
    [Fact]
    public async Task UpdateProfileAsync_NoCurrencyGiven_KeepsTheOneStored()
    {
        await using var db = await CreateDbAsync();
        var orgId = await SeedSupplierAsync(db, "CHF");

        var profile = await CreateService(db).UpdateProfileAsync(orgId, "Nuovo nome", null, null, null, null, null, null);

        Assert.Equal("CHF", profile!.Currency);
    }

    [Theory]
    [InlineData("chf", "CHF")]
    [InlineData("EUR", "EUR")]
    public async Task UpdateProfileAsync_SupportedCurrencyWithNoWorkInProgress_IsStoredNormalised(string given, string stored)
    {
        await using var db = await CreateDbAsync();
        var orgId = await SeedSupplierAsync(db, given.Equals("EUR", StringComparison.OrdinalIgnoreCase) ? "CHF" : "EUR");

        var profile = await CreateService(db).UpdateProfileAsync(orgId, null, null, null, null, null, null, null, currency: given);

        Assert.Equal(stored, profile!.Currency);
    }

    [Theory]
    [InlineData("USD")]
    [InlineData("EURO")]
    public async Task UpdateProfileAsync_UnsupportedCurrency_IsRefusedAndNothingChanges(string given)
    {
        await using var db = await CreateDbAsync();
        var orgId = await SeedSupplierAsync(db, "EUR");

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() =>
            CreateService(db).UpdateProfileAsync(orgId, null, null, null, null, null, null, null, currency: given));

        Assert.Equal(SupplierCurrency.InvalidCode, ex.Code);
        Assert.Equal("EUR", (await db.SupplierProfiles.AsNoTracking().SingleAsync()).Currency);
    }

    [Fact]
    public async Task UpdateProfileAsync_OtherCurrencyWhileARequestIsOpen_IsRefusedAsLocked()
    {
        await using var db = await CreateDbAsync();
        var orgId = await SeedSupplierAsync(db, "EUR");
        db.ServiceRequests.Add(new ServiceRequest { SupplierOrgId = orgId, Status = ServiceRequestStatus.PresoInCarico });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() =>
            CreateService(db).UpdateProfileAsync(orgId, null, null, null, null, null, null, null, currency: "CHF"));

        Assert.Equal(SupplierCurrency.LockedCode, ex.Code);
        Assert.Equal("EUR", (await db.SupplierProfiles.AsNoTracking().SingleAsync()).Currency);
    }

    [Fact]
    public async Task UpdateProfileAsync_SameCurrencyWhileARequestIsOpen_IsNotLocked()
    {
        await using var db = await CreateDbAsync();
        var orgId = await SeedSupplierAsync(db, "EUR");
        db.ServiceRequests.Add(new ServiceRequest { SupplierOrgId = orgId, Status = ServiceRequestStatus.PresoInCarico });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var profile = await CreateService(db).UpdateProfileAsync(orgId, "Altro nome", null, null, null, null, null, null, currency: "EUR");

        Assert.Equal("EUR", profile!.Currency);
    }

    [Fact]
    public async Task UpdateProfileAsync_OtherCurrencyWhenEveryRequestIsOver_IsAllowed()
    {
        await using var db = await CreateDbAsync();
        var orgId = await SeedSupplierAsync(db, "EUR");
        db.ServiceRequests.Add(new ServiceRequest { SupplierOrgId = orgId, Status = ServiceRequestStatus.Pagato });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var profile = await CreateService(db).UpdateProfileAsync(orgId, null, null, null, null, null, null, null, currency: "CHF");

        Assert.Equal("CHF", profile!.Currency);
    }

    [Theory]
    [InlineData("EUR", "EUR", true)]
    [InlineData("chf", "CHF", true)]
    [InlineData("CHF", "EUR", false)]
    [InlineData(null, "EUR", true)]
    [InlineData("EUR", "CHF", false)]
    public void Serves_ComparesTheNormalisedCurrencies(string? supplier, string? property, bool expected)
    {
        Assert.Equal(expected, SupplierCurrency.Serves(supplier, property));
    }

    private static async Task<Guid> SeedSupplierAsync(AppDbContext db, string currency)
    {
        var org = new OrgEntity
        {
            Name = "Valuta Srl",
            Slug = $"valuta-{Guid.NewGuid():N}"[..30],
            DisplayName = "Valuta Srl",
            ContactEmail = $"{Guid.NewGuid():N}@example.com",
            OrgType = OrgType.Supplier,
        };
        db.Orgs.Add(org);
        db.SupplierProfiles.Add(new SupplierProfile
        {
            OrgId = org.Id,
            Email = org.ContactEmail,
            LegalName = org.DisplayName,
            Phone = "+41 91 333333",
            Status = SupplierStatus.Active,
            Bio = "Pulizie tra un ospite e l'altro",
            ComuniJson = """["Roma"]""",
            CategoriesJson = """["cleaning"]""",
            Currency = currency,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return org.Id;
    }

    private static SupplierService CreateService(AppDbContext db)
    {
        var flags = new TestFeatureFlags();
        return new(
            db,
            Mock.Of<IEmailQueue>(),
            EmailTestHelpers.Links(),
            Mock.Of<ISafeExternalHttpClient>(),
            ComuneTestServices.Pilots(db),
            ComuneTestServices.Directory(db),
            ComuneTestServices.Matcher(db, flags),
            LegalTestServices.Legal(),
            NullLogger<SupplierService>.Instance,
            flags);
    }

    private static async Task<AppDbContext> CreateDbAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        await ComuneTestData.ImportSampleAsync(db);
        return db;
    }
}
