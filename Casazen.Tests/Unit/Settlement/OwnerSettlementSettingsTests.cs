using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Settlement;

public class OwnerSettlementSettingsTests
{
    private static readonly Guid OrgId = Guid.NewGuid();

    [Theory]
    [InlineData(7508, 9, InvoiceSeriesPlacement.Hidden, "QI", "000007508")]
    [InlineData(407, 9, InvoiceSeriesPlacement.Suffix, "QI", "000000407/QI")]
    [InlineData(7, 0, InvoiceSeriesPlacement.Prefix, "PM2026", "PM2026/7")]
    [InlineData(12, 4, InvoiceSeriesPlacement.Prefix, "PM2026", "PM2026/0012")]
    public void Display_PadsAndPlacesTheSeries_AsTheCompanyPrintsIt(int number, int digits, InvoiceSeriesPlacement placement, string series, string expected)
    {
        Assert.Equal(expected, FiscalNumberFormat.Display(series, number, digits, placement));
    }

    [Fact]
    public async Task SaveAsync_PrecisionAndBounds_RoundTripOrRejectTheWholeDraft()
    {
        var (_, service, property) = await WorldAsync();
        var rule = Rule(null, 19.1037m) with { Priority = 2, MinNights = 5, MaxNights = 10, MinimumFee = 15m, MaximumFee = 45m, ApplyDocumentRouting = true };
        var charge = new PercentChargeModel(null, "TEST", 19.1037m, true, true, false, 8.1m, false, null, null,
            rule.Channels, rule.DateReference, rule.ValidFrom, null, PercentChargeBasis.Independent);
        var saved = await service.SaveAsync(OrgId, property, Settings(rule) with { PercentCharges = [charge] }, null);
        Assert.Equal(rule.ManagerPercent, saved.Rules.Single().ManagerPercent);
        Assert.True(saved.Rules.Single().ApplyDocumentRouting);
        Assert.Equal(PercentChargeBasis.Independent, saved.PercentCharges.Single().Basis);
        Assert.Equal(19.1037m, saved.PercentCharges.Single().Percent);
        foreach (var invalid in new[] { rule with { ManagerPercent = 19.10371m }, rule with { MinNights = 11 }, rule with { MaximumFee = 1m }, rule with { Priority = -1 } })
            await Assert.ThrowsAsync<DomainRuleException>(() => service.SaveAsync(OrgId, property, Settings(invalid), null));
        Assert.Equal(19.1037m, (await service.GetAsync(OrgId, property)).PercentCharges.Single().Percent);
    }

    [Fact]
    public async Task SaveAsync_ReplacesTheRowsOfTheProperty_KeepingTheOnesWithTheirId()
    {
        var (db, service, propertyId) = await WorldAsync();
        var first = await service.SaveAsync(OrgId, propertyId, Settings(Rule(null, 30.5m), Rule(null, 0m, SettlementChannel.Pms)), null);
        Assert.Equal(2, first.Rules.Count);

        var kept = first.Rules.Single(r => r.ManagerPercent == 30.5m);
        var second = await service.SaveAsync(OrgId, propertyId, Settings(kept with { ManagerPercent = 25m }), null);

        var rule = Assert.Single(second.Rules);
        Assert.Equal((kept.Id, 25m), (rule.Id, rule.ManagerPercent));
        Assert.Equal([SettlementChannel.BookingCom, SettlementChannel.MarriottHv], rule.Channels);
        Assert.Equal(1, await db.PropertySettlementRules.CountAsync());
    }

    [Fact]
    public async Task SaveAsync_ARowWithoutChannelsOrAPeriodBackwards_IsRefusedWithItsSection()
    {
        var (_, service, propertyId) = await WorldAsync();

        var noChannels = await Assert.ThrowsAsync<DomainRuleException>(() => service.SaveAsync(OrgId, propertyId, Settings(Rule(null, 30m) with { Channels = [] }), null));
        var backwards = await Assert.ThrowsAsync<DomainRuleException>(
            () => service.SaveAsync(OrgId, propertyId, Settings(Rule(null, 30m) with { ValidTo = new DateOnly(2020, 1, 1) }), null));

        Assert.Equal((OwnerSettlementErrors.Invalid, "rules"), (noChannels.Code, noChannels.Extensions!["field"]));
        Assert.Equal("rules", backwards.Extensions!["field"]);
    }

    [Fact]
    public async Task SetOwnerCompanies_OnlyAnotherCompanyOfTheOrganization_IsAccepted()
    {
        var (db, service, _) = await WorldAsync();
        var owner = new PropertyOwner { OrgId = OrgId, FirstName = "TEST", LastName = "Owner", Email = "owner@example.com" };
        var organization = new OrgFiscalIssuerProfile { OrgId = OrgId, LegalName = "TEST Agenzia Srl" };
        db.PropertyOwners.Add(owner);
        db.OrgFiscalIssuerProfiles.Add(organization);
        await db.SaveChangesAsync();
        var company = await service.SaveCompanyAsync(OrgId, null, new SettlementCompanyCommand { LegalName = "TEST Seconda Srl", CountryCode = "IT" }, null);

        var refused = await Assert.ThrowsAsync<NotFoundException>(() => service.SetOwnerCompaniesAsync(OrgId, owner.Id, new OwnerCompanies(organization.Id, null)));
        var saved = await service.SetOwnerCompaniesAsync(OrgId, owner.Id, new OwnerCompanies(null, company.Id));

        Assert.Equal(OwnerSettlementErrors.CompanyNotFound, refused.Code);
        Assert.Equal(new OwnerCompanies(null, company.Id), saved);
        Assert.NotEmpty(company.MissingFields);
        var companies = await service.ListCompaniesAsync(OrgId);
        Assert.True(companies[0].IsOrganization);
        Assert.Equal(company.Id, companies[1].Id);
    }

    private static async Task<(AppDbContext Db, OwnerSettlementSettingsService Service, Guid PropertyId)> WorldAsync()
    {
        var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"Settlement_{Guid.NewGuid()}").Options, NullTenantContext.Instance, TestDataProtection.Shared);
        var property = new Property { OrgId = OrgId, OwnerId = "auth0|agency", Name = "TEST Casa", Address = "Via 1", City = "Roma", Currency = "EUR" };
        db.Orgs.Add(new Core.Entities.Org { Id = OrgId, Name = "TEST Agenzia", Slug = "test-" + Guid.NewGuid().ToString("N")[..8] });
        db.Properties.Add(property);
        await db.SaveChangesAsync();
        var service = new OwnerSettlementSettingsService(
            db, new Mock<IFileStorage>().Object, TaxRuleCatalogs.Resolver(), new FakeTimeProvider(new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero)),
            NullLogger<OwnerSettlementSettingsService>.Instance);
        return (db, service, property.Id);
    }

    private static PropertySettlementSettings Settings(params SettlementRuleModel[] rules) => new(rules, [], [], []);

    private static SettlementRuleModel Rule(Guid? id, decimal percent, params SettlementChannel[] channels) => new(
        id, channels.Length > 0 ? channels : [SettlementChannel.BookingCom, SettlementChannel.MarriottHv], new DateOnly(2025, 5, 1), null, SettlementDateReference.Departure,
        percent, ManagerPercentBase.StayOnly, true, false, null, SettlementParty.PropertyManager, SettlementTaxTreatment.Exclude, true, true,
        SettlementDocumentTarget.Owner, SettlementDocumentTarget.PropertyManager, SettlementDocumentTarget.PropertyManager, SettlementDocumentTarget.PropertyManager, 22m);
}
