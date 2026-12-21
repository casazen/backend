using System.Xml.Linq;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// E24/F01/US01/T01 (NF-120): the default cleaner of a property, with the price and the time agreed, single and in bulk. A supplier is checked as a service request checks
/// it (active, covers the comune), a member of the staff as the person in charge of a property is (active, reaches it), the price is in the currency of the property, and a
/// bulk save answers for each property and never says «all saved» when one was not. On EF InMemory, on the world of <see cref="ServiceRequestScenario"/> (one host, one
/// property in comune H501, one active supplier that covers it) and on the one of <see cref="HostScopeScenario"/> (a collaborator «Solo alcuni», a second org).
/// </summary>
public class PropertyCleaningSetupServiceTests
{
    private const string Actor = "auth0|actor";

    private static PropertyCleaningSetupService Service(ServiceRequestScenario scenario) =>
        new(scenario.Db, scenario.Kit.Matcher, NullLogger<PropertyCleaningSetupService>.Instance, scenario.Clock, scenario.Flags);

    private static PropertyCleaningSetupService Service(AppDbContext db) =>
        new(db, ComuneTestServices.Matcher(db), NullLogger<PropertyCleaningSetupService>.Instance, new FakeTimeProvider(HostScopeScenario.Now));

    private static CleaningSetupInput Supplier(Guid supplierOrgId, int? price = 7500, string? currency = "EUR", bool active = true) =>
        new(PropertyCleanerKind.Supplier, supplierOrgId, null, price, currency, null, null, active);

    private static CleaningSetupInput Staff(string userId, int? price = null, string? currency = null, bool active = true) =>
        new(PropertyCleanerKind.Staff, null, userId, price, currency, null, null, active);

    private static async Task<Guid> AddSupplierAsync(AppDbContext db, string comune, SupplierStatus status = SupplierStatus.Active)
    {
        var org = new OrgEntity
        {
            Name = "Altro fornitore",
            Slug = $"altro-{Guid.NewGuid():N}"[..20],
            DisplayName = "Altro fornitore",
            ContactEmail = "altro@test.com",
            OrgType = OrgType.Supplier,
        };
        db.Orgs.Add(org);
        db.SupplierProfiles.Add(new SupplierProfile
        {
            GuestPortalMarketplaceEnabled = true,
            OrgId = org.Id,
            Email = "altro@test.com",
            LegalName = "Altro Srl",
            Phone = "+39 06 000000",
            Status = status,
            ComuniJson = $"[\"{comune}\"]",
            CategoriesJson = "[\"cleaning\"]",
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return org.Id;
    }

    private static async Task AddProfileToWorldSupplierAsync(AppDbContext db, HostScopeWorld world, SupplierStatus status = SupplierStatus.Active)
    {
        db.SupplierProfiles.Add(new SupplierProfile
        {
            GuestPortalMarketplaceEnabled = true,
            OrgId = world.SupplierOrgId,
            Email = "fornitore@test.com",
            LegalName = "Fornitore Srl",
            Phone = "+39 080 000000",
            Status = status,
            ComuniJson = "[\"Ostuni\"]",
            CategoriesJson = "[\"cleaning\"]",
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static async Task ChangeAsync<T>(AppDbContext db, Guid id, Action<T> change)
        where T : class
    {
        db.ChangeTracker.Clear();
        var row = await db.Set<T>().FindAsync(id) ?? throw new InvalidOperationException("No such row.");
        change(row);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task CleaningSetup_SupplierOutsideComuneRefused_Test()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var service = Service(scenario);
        var outside = await AddSupplierAsync(scenario.Db, "F205");

        var error = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(outside), Actor));

        Assert.Equal(PropertyCleaningSetupRules.SupplierOutsideComune, error.Code);
        Assert.Empty(await scenario.Db.PropertyCleaningSetups.ToListAsync());

        var saved = await service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId), Actor);

        Assert.True(saved.Configured);
        Assert.Equal(scenario.SupplierOrgId, saved.SupplierOrgId);
        Assert.Equal("Supplier Srl", saved.SupplierName);
        var row = await scenario.Db.PropertyCleaningSetups.SingleAsync();
        Assert.Equal((scenario.HostOrgId, scenario.PropertyId, PropertyCleanerKind.Supplier, 7500, true), (row.OrgId, row.PropertyId, row.CleanerKind, row.PriceCents, row.Active));
        Assert.Equal(Actor, row.UpdatedByUserId);
    }

    [Fact]
    public async Task CleaningSetup_OtherOrganizationProperty404_Test()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var service = Service(scenario);
        var otherOrg = scenario.SupplierOrgId;

        var read = await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(otherOrg, scenario.PropertyId));
        var write = await Assert.ThrowsAsync<NotFoundException>(
            () => service.SaveAsync(otherOrg, scenario.PropertyId, Supplier(scenario.SupplierOrgId), Actor));
        var bulk = Assert.Single(await service.SaveBulkAsync(
            otherOrg, new HostScope(otherOrg), [scenario.PropertyId], Supplier(scenario.SupplierOrgId), Actor));

        Assert.Equal("property_not_found", read.Code);
        Assert.Equal("property_not_found", write.Code);
        Assert.Equal(("property_not_found", false), (bulk.Code, bulk.Saved));
        Assert.Empty(await scenario.Db.PropertyCleaningSetups.ToListAsync());
        await Assert.ThrowsAsync<ArgumentException>(
            () => service.SaveBulkAsync(scenario.HostOrgId, new HostScope(otherOrg), [scenario.PropertyId], Supplier(scenario.SupplierOrgId), Actor));
    }

    [Fact]
    public async Task CleaningSetup_BulkReportsEachResult_Test()
    {
        await using var db = HostScopeScenario.NewInMemoryDb();
        var world = await HostScopeScenario.SeedAsync(db);
        await AddProfileToWorldSupplierAsync(db, world);
        await ChangeAsync<Property>(db, world.Hidden.Id, p => p.City = "Milano");
        var unknown = Guid.NewGuid();

        var results = await Service(db).SaveBulkAsync(
            world.OrgId,
            world.OrgWide,
            [world.Granted.Id, world.Hidden.Id, world.OtherOrgProperty.Id, unknown, world.Granted.Id],
            Supplier(world.SupplierOrgId),
            Actor);

        Assert.Equal([world.Granted.Id, world.Hidden.Id, world.OtherOrgProperty.Id, unknown], results.Select(r => r.PropertyId));
        Assert.Equal([true, false, false, false], results.Select(r => r.Saved));
        Assert.Equal(
            [null, PropertyCleaningSetupRules.SupplierOutsideComune, "property_not_found", "property_not_found"],
            results.Select(r => r.Code));
        Assert.Equal(1, results.Count(r => r.Saved));
        Assert.Equal(world.Granted.Id, (await db.PropertyCleaningSetups.AsNoTracking().SingleAsync()).PropertyId);
    }

    [Fact]
    public async Task Bulk_ACollaboratorWithSomeProperties_SavesOnlyThoseItWasGiven()
    {
        await using var db = HostScopeScenario.NewInMemoryDb();
        var world = await HostScopeScenario.SeedAsync(db);
        await AddProfileToWorldSupplierAsync(db, world);

        var results = await Service(db).SaveBulkAsync(
            world.OrgId, world.Restricted, [world.Granted.Id, world.Hidden.Id], Supplier(world.SupplierOrgId), Actor);

        Assert.Equal([true, false], results.Select(r => r.Saved));
        Assert.Equal("property_not_found", results[1].Code);
        Assert.Equal([world.Granted.Id], await db.PropertyCleaningSetups.AsNoTracking().Select(s => s.PropertyId).ToListAsync());
    }

    [Fact]
    public async Task Bulk_AnEmptyList_ATooLongOne_AndAWrongBody_AreRefusedBeforeAnythingIsSaved()
    {
        await using var db = HostScopeScenario.NewInMemoryDb();
        var world = await HostScopeScenario.SeedAsync(db);
        await AddProfileToWorldSupplierAsync(db, world);
        var service = Service(db);

        var empty = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveBulkAsync(world.OrgId, world.OrgWide, [], Supplier(world.SupplierOrgId), Actor));
        var tooMany = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveBulkAsync(
                world.OrgId,
                world.OrgWide,
                [.. Enumerable.Range(0, PropertyCleaningSetupRules.MaxBulkProperties + 1).Select(_ => Guid.NewGuid())],
                Supplier(world.SupplierOrgId),
                Actor));
        var wrongBody = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveBulkAsync(world.OrgId, world.OrgWide, [world.Granted.Id], Supplier(world.SupplierOrgId, price: null), Actor));

        Assert.Equal(PropertyCleaningSetupRules.BulkEmpty, empty.Code);
        Assert.Equal(PropertyCleaningSetupRules.BulkTooMany, tooMany.Code);
        Assert.Equal(PropertyCleaningSetupRules.PriceInvalid, wrongBody.Code);
        Assert.Empty(await db.PropertyCleaningSetups.ToListAsync());
    }

    [Fact]
    public async Task Price_ComesWithTheCurrencyOfTheProperty_NeverAnother()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var service = Service(scenario);

        var other = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId, currency: "CHF"), Actor));
        var none = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId, currency: null), Actor));
        var lower = await service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId, currency: " eur "), Actor);

        Assert.Equal(PropertyCleaningSetupRules.CurrencyMismatch, other.Code);
        Assert.Equal("EUR", Assert.Single(other.MessageArgs));
        Assert.Equal(PropertyCleaningSetupRules.CurrencyRequired, none.Code);
        Assert.Equal(("EUR", 7500), (lower.Currency, lower.PriceCents));

        await ChangeAsync<Property>(scenario.Db, scenario.PropertyId, p => p.Currency = "CHF");
        var swiss = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId, currency: "EUR"), Actor));
        Assert.Equal(PropertyCleaningSetupRules.CurrencyMismatch, swiss.Code);
        Assert.Equal("CHF", Assert.Single(swiss.MessageArgs));
    }

    [Fact]
    public async Task CleaningSetup_SupplierThatWorksInAnotherCurrencyRefused_Test()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var service = Service(scenario);
        await ChangeAsync<Property>(scenario.Db, scenario.PropertyId, p => p.Currency = "CHF");

        var refused = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId, currency: "CHF"), Actor));

        Assert.Equal(PropertyCleaningSetupRules.SupplierCurrencyMismatch, refused.Code);
        Assert.Equal(["EUR", "CHF"], refused.MessageArgs.Cast<string>());
        Assert.Empty(await scenario.Db.PropertyCleaningSetups.ToListAsync());

        var kept = await service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId, currency: "CHF", active: false), Actor);
        Assert.False(kept.Active);

        var supplier = await scenario.Db.SupplierProfiles.SingleAsync(sp => sp.OrgId == scenario.SupplierOrgId);
        supplier.Currency = "CHF";
        await scenario.Db.SaveChangesAsync();
        var saved = await service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId, currency: "CHF"), Actor);
        Assert.True(saved.Active);
        Assert.Equal("CHF", saved.Currency);
    }

    [Fact]
    public async Task SaveAsync_CrossCurrencySuppliersOn_KeepsASupplierOfAnotherCurrency_WithThePriceInThePropertyCurrency()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        scenario.Flags.Set(FeatureFlags.CrossCurrencySuppliers, true);
        var service = Service(scenario);
        await ChangeAsync<Property>(scenario.Db, scenario.PropertyId, p => p.Currency = "CHF");

        var saved = await service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId, currency: "CHF"), Actor);
        var wrongPrice = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId, currency: "EUR"), Actor));

        Assert.Equal((true, "CHF"), (saved.Active, saved.Currency));
        Assert.Equal(PropertyCleaningSetupRules.CurrencyMismatch, wrongPrice.Code);
    }

    [Fact]
    public async Task Bulk_AHouseInAnotherCurrency_TakesOnlyASupplierInThatCurrency_AndTheOthersAreSaved()
    {
        await using var db = HostScopeScenario.NewInMemoryDb();
        var world = await HostScopeScenario.SeedAsync(db);
        await AddProfileToWorldSupplierAsync(db, world);
        await ChangeAsync<Property>(db, world.Hidden.Id, p => p.Currency = "CHF");
        var service = Service(db);

        var inFrancs = await service.SaveBulkAsync(world.OrgId, world.OrgWide, [world.Hidden.Id], Supplier(world.SupplierOrgId, currency: "CHF"), Actor);
        var mixed = await service.SaveBulkAsync(world.OrgId, world.OrgWide, [world.Granted.Id, world.Hidden.Id], Supplier(world.SupplierOrgId), Actor);

        var refused = Assert.Single(inFrancs);
        Assert.Equal((false, PropertyCleaningSetupRules.SupplierCurrencyMismatch), (refused.Saved, refused.Code));
        Assert.Equal(["EUR", "CHF"], refused.MessageArgs.Cast<string>());
        Assert.Equal([true, false], mixed.Select(r => r.Saved));
        Assert.Equal([null, PropertyCleaningSetupRules.CurrencyMismatch], mixed.Select(r => r.Code));
        Assert.Equal([world.Granted.Id], await db.PropertyCleaningSetups.AsNoTracking().Select(s => s.PropertyId).ToListAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(10_000_001)]
    public async Task Price_OfASupplier_IsRequiredFromOneCentToTheBoundOfARequest(int? price)
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();

        var error = await Assert.ThrowsAsync<DomainRuleException>(
            () => Service(scenario).SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId, price), Actor));

        Assert.Equal(PropertyCleaningSetupRules.PriceInvalid, error.Code);
    }

    [Fact]
    public async Task Cleaner_IsOneOfTheTwoKinds_AndOnlyTheColumnsOfItsKind()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var service = Service(scenario);

        var none = await Assert.ThrowsAsync<DomainRuleException>(() => service.SaveAsync(
            scenario.HostOrgId, scenario.PropertyId, new CleaningSetupInput(null, null, null, 100, "EUR", null, null), Actor));
        var both = await Assert.ThrowsAsync<DomainRuleException>(() => service.SaveAsync(
            scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId) with { StaffUserId = "auth0|someone" }, Actor));
        var supplierWithoutOrg = await Assert.ThrowsAsync<DomainRuleException>(() => service.SaveAsync(
            scenario.HostOrgId, scenario.PropertyId, Supplier(Guid.Empty), Actor));
        var staffWithSupplier = await Assert.ThrowsAsync<DomainRuleException>(() => service.SaveAsync(
            scenario.HostOrgId, scenario.PropertyId, Staff(ServiceRequestScenario.HostUserId) with { SupplierOrgId = scenario.SupplierOrgId }, Actor));
        Assert.Equal(PropertyCleaningSetupRules.StaffNotSupported, staffWithSupplier.Code);
        var unknownSupplier = await Assert.ThrowsAsync<DomainRuleException>(() => service.SaveAsync(
            scenario.HostOrgId, scenario.PropertyId, Supplier(Guid.NewGuid()), Actor));

        Assert.Equal(PropertyCleaningSetupRules.CleanerRequired, none.Code);
        Assert.Equal(PropertyCleaningSetupRules.CleanerMismatch, both.Code);
        Assert.Equal(PropertyCleaningSetupRules.CleanerMismatch, supplierWithoutOrg.Code);
        Assert.Equal(PropertyCleaningSetupRules.SupplierNotFound, unknownSupplier.Code);
        Assert.Empty(await scenario.Db.PropertyCleaningSetups.ToListAsync());
    }

    [Theory]
    [InlineData(SupplierStatus.Pending)]
    [InlineData(SupplierStatus.Suspended)]
    public async Task Supplier_ThatIsNotActive_IsRefused_ButAnInactiveSetupIsOnlyKept(SupplierStatus status)
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var service = Service(scenario);
        await scenario.SetSupplierStatusAsync(status);

        var error = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId), Actor));
        var kept = await service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId, active: false), Actor);

        Assert.Equal(PropertyCleaningSetupRules.SupplierInactive, error.Code);
        Assert.False(kept.Active);
        Assert.True(kept.Configured);
    }

    [Fact]
    public async Task Staff_IsNoLongerACleaner_AMemberRegistersAsASupplier()
    {
        await using var db = HostScopeScenario.NewInMemoryDb();
        var world = await HostScopeScenario.SeedAsync(db);
        var service = Service(db);

        var active = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveAsync(world.OrgId, world.Granted.Id, Staff(world.OwnerUserId, 4000, "EUR"), Actor));
        var inactive = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveAsync(world.OrgId, world.Granted.Id, Staff(world.OwnerUserId, active: false), Actor));
        var bulk = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveBulkAsync(world.OrgId, world.OrgWide, [world.Granted.Id], Staff(world.OwnerUserId), Actor));

        Assert.All([active, inactive, bulk], error => Assert.Equal(PropertyCleaningSetupRules.StaffNotSupported, error.Code));
        Assert.Empty(await db.PropertyCleaningSetups.ToListAsync());
    }

    [Fact]
    public async Task APropertyInLongRentMode_HasNoStaysToClean()
    {
        await using var db = HostScopeScenario.NewInMemoryDb();
        var world = await HostScopeScenario.SeedAsync(db);
        await ChangeAsync<Property>(db, world.Hidden.Id, p => p.RentalMode = RentalMode.Long);

        var error = await Assert.ThrowsAsync<DomainRuleException>(
            () => Service(db).SaveAsync(world.OrgId, world.Hidden.Id, Supplier(Guid.NewGuid()), Actor));

        Assert.Equal("property_not_bookable_in_long_mode", error.Code);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(1441)]
    public async Task Duration_IsFiveMinutesToADay(int minutes)
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();

        var error = await Assert.ThrowsAsync<DomainRuleException>(() => Service(scenario).SaveAsync(
            scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId) with { DurationMinutes = minutes }, Actor));

        Assert.Equal(PropertyCleaningSetupRules.DurationInvalid, error.Code);
    }

    [Fact]
    public async Task StartTime_IsInWholeMinutes()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();

        var error = await Assert.ThrowsAsync<DomainRuleException>(() => Service(scenario).SaveAsync(
            scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId) with { StartTime = new TimeOnly(11, 0, 30) }, Actor));

        Assert.Equal(PropertyCleaningSetupRules.StartTimeInvalid, error.Code);
    }

    [Fact]
    public async Task Save_ReplacesTheSetup_AndTheAnswerSaysTheTimeAndTheLengthThatApply()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var service = Service(scenario);
        await ChangeAsync<Property>(scenario.Db, scenario.PropertyId, p => p.CheckOutBy = new TimeOnly(11, 0));
        scenario.Db.OrgMembers.Add(new OrgMember { OrgId = scenario.HostOrgId, UserId = ServiceRequestScenario.HostUserId, Role = OrgRole.Owner });
        await scenario.Db.SaveChangesAsync();

        var defaults = await service.GetAsync(scenario.HostOrgId, scenario.PropertyId);
        var first = await service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId), Actor);
        var timed = await service.SaveAsync(
            scenario.HostOrgId,
            scenario.PropertyId,
            Supplier(scenario.SupplierOrgId) with { StartTime = new TimeOnly(12, 30), DurationMinutes = 90 },
            Actor);

        Assert.False(defaults.Configured);
        Assert.Equal((new TimeOnly(11, 0), CleaningSchedule.DefaultDurationMinutes, "EUR"), (defaults.EffectiveStartTime, defaults.EffectiveDurationMinutes, defaults.Currency));
        Assert.Null(first.StartTime);
        Assert.Null(first.DurationMinutes);
        Assert.Equal((new TimeOnly(11, 0), 120), (first.EffectiveStartTime, first.EffectiveDurationMinutes));
        Assert.Equal((new TimeOnly(12, 30), new TimeOnly(12, 30), 90, 90), (timed.StartTime, timed.EffectiveStartTime, timed.DurationMinutes, timed.EffectiveDurationMinutes));
        var row = await scenario.Db.PropertyCleaningSetups.AsNoTracking().SingleAsync();
        Assert.Equal(scenario.SupplierOrgId, row.SupplierOrgId);
        Assert.Equal(new TimeOnly(12, 30), row.StartTime);
    }

    [Fact]
    public async Task View_SaysWhetherTheSupplierIsOneOfTheTrustedOnes()
    {
        using var scenario = await ServiceRequestScenario.CreateAsync();
        var service = Service(scenario);

        var plain = await service.SaveAsync(scenario.HostOrgId, scenario.PropertyId, Supplier(scenario.SupplierOrgId), Actor);
        scenario.Db.TrustedSuppliers.Add(new TrustedSupplier
        {
            OrgId = scenario.HostOrgId,
            SupplierOrgId = scenario.SupplierOrgId,
            AssignedPropertyIds = [Guid.NewGuid()],
            CreatedAt = scenario.Clock.GetUtcNow().UtcDateTime,
        });
        await scenario.Db.SaveChangesAsync();
        var elsewhere = await service.GetAsync(scenario.HostOrgId, scenario.PropertyId);
        var trusted = await scenario.Db.TrustedSuppliers.SingleAsync();
        trusted.AssignedPropertyIds = [];
        await scenario.Db.SaveChangesAsync();
        var everywhere = await service.GetAsync(scenario.HostOrgId, scenario.PropertyId);

        Assert.False(plain.SupplierIsTrusted);
        Assert.False(elsewhere.SupplierIsTrusted);
        Assert.True(everywhere.SupplierIsTrusted);
    }

    [Fact]
    public void Messages_OfTheSetupAndTheAutomation_ExistInItalianAndEnglish()
    {
        var root = RepositoryRoot();
        var italian = Keys(Path.Combine(root, "Casazen.Web", "Resources", "SharedResources.resx"));
        var english = Keys(Path.Combine(root, "Casazen.Web", "Resources", "SharedResources.en.resx"));
        string[] keys =
        [
            .. PropertyCleaningSetupRules.MessageKeys,
            "ServiceRequestCannotReschedule",
            "CleaningAutomationSetupInvalid",
            "CleaningAutomationStaffNotSupported",
            "CleaningAutomationSupplierCurrencyMismatch",
            InternalActivityErrors.CancelledMessageKey,
        ];

        Assert.All(keys, key =>
        {
            Assert.True(italian.TryGetValue(key, out var it) && !string.IsNullOrWhiteSpace(it), $"{key}: missing in Italian");
            Assert.True(english.TryGetValue(key, out var en) && !string.IsNullOrWhiteSpace(en), $"{key}: missing in English");
            Assert.NotEqual(it, en);
        });
    }

    private static Dictionary<string, string> Keys(string path) =>
        XDocument.Load(path).Root!
            .Elements("data")
            .ToDictionary(e => (string)e.Attribute("name")!, e => (string?)e.Element("value") ?? string.Empty, StringComparer.Ordinal);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Casazen.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Casazen.sln not found above the test output folder.");
    }
}
