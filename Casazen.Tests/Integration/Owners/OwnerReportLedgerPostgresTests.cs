using Casazen.Core.Authorization;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.ServiceRequests.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Owners;

public class OwnerReportLedgerPostgresTests
{
    [PostgresFact]
    public async Task ReadAsync_ClosedAndOpenMonth_ClosedStaysAsPosted_OpenIsAForecast()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var host = new Casazen.Core.Entities.Org { Slug = $"intervention-host-{Guid.NewGuid():N}", Name = "TEST Agenzia" };
        var supplier = new Casazen.Core.Entities.Org { Slug = $"intervention-supplier-{Guid.NewGuid():N}", Name = "TEST Manutenzioni", OrgType = OrgType.Supplier };
        db.Orgs.AddRange(host, supplier);
        await db.SaveChangesAsync();

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        var options = Microsoft.Extensions.Options.Options.Create(new OwnerAccountingOptions());
        var fiscal = new OwnerFiscalProfileService(db, clock, NullLogger<OwnerFiscalProfileService>.Instance);
        var mandates = new OwnerMandateService(db, clock, options, NullLogger<OwnerMandateService>.Instance);
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.InterventionPayer)).Returns(true);
        var service = new OwnerAccountingService(
            db, fiscal, clock, NullLogger<OwnerAccountingService>.Instance, options, cleaningCosts: new CleaningCostSource(db), featureFlags: flags.Object);

        var policy = await fiscal.CreatePolicyAsync(host.Id, new OwnerAccountingPolicyCommand
        {
            Jurisdiction = "CH",
            RuleCode = "TEST-CH",
            Version = "1",
            ValidFrom = new DateOnly(2026, 1, 1),
            SourceUrl = "https://example.com/test-rule",
            SourceSha256 = new string('d', 64),
            Parameters = new OwnerAccountingRuleParameters { WithholdingApplies = false, Rounding = "half_even", RetentionYears = 10 },
        }, null);
        await fiscal.ApprovePolicyAsync(host.Id, policy.Id, "TEST Commercialista", null);

        var property = new Property { OrgId = host.Id, OwnerId = "auth0|agency", Name = "TEST Casa Lago", Address = "Via 1", City = "Lugano", Currency = "CHF" };
        db.Properties.Add(property);
        var owners = new List<Guid>();
        foreach (var share in new[] { 70m, 30m })
        {
            var owner = new PropertyOwner { OrgId = host.Id, FirstName = "TEST", LastName = "Proprietario", Email = $"{Guid.NewGuid():N}@example.com" };
            db.PropertyOwners.Add(owner);
            db.PropertyOwnerships.Add(new PropertyOwnership
            {
                OrgId = host.Id,
                PropertyId = property.Id,
                PropertyOwnerId = owner.Id,
                SharePercent = share,
                OwnershipStart = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            await db.SaveChangesAsync();
            await fiscal.SaveProfileAsync(host.Id, owner.Id, new OwnerFiscalProfileCommand
            {
                ValidFrom = new DateOnly(2026, 1, 1),
                EntityKind = OwnerEntityKind.NaturalPerson,
                LegalName = "TEST Proprietario",
                TaxResidenceCountry = "CH",
                LegalAddress = "Via del Test 1, Lugano",
                ForeignTaxId = "756123456789",
                SettlementCurrency = "CHF",
                BankAccountReference = "CH9300762011623852957",
                RevenueRecognitionRule = "cash",
                TaxJurisdiction = "CH",
                AccountingPolicyId = policy.Id,
            }, null);
            await mandates.CreateVersionAsync(
                new HostScope(host.Id), owner.Id, new OwnerMandateCommand { ValidFrom = new DateOnly(2026, 1, 1), CommissionPercent = 0m }, null);
            owners.Add(owner.Id);
        }

        var october = Intervention(host.Id, property.Id, supplier.Id, 10, 15000);
        var november = Intervention(host.Id, property.Id, supplier.Id, 11, 20000);
        db.ServiceRequests.AddRange(october, november);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await service.PostPeriodAsync(host.Id, 2026, 10, null);
        db.OwnerClosePeriods.AddRange(owners.Select(id => new OwnerClosePeriod
        {
            OrgId = host.Id,
            PropertyOwnerId = id,
            PeriodYear = 2026,
            PeriodMonth = 10,
            Status = OwnerClosePeriodStatus.Closed,
        }));
        (await db.ServiceRequests.SingleAsync(r => r.Id == october.Id)).FinalAmountCents = 99900;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var entriesBefore = await db.OwnerLedgerEntries.CountAsync();

        var ledger = await service.ReadAsync(host.Id, [property.Id], new ReportPeriod(new DateOnly(2026, 10, 1), new DateOnly(2026, 11, 30)));

        Assert.NotNull(ledger.Months);
        Assert.Equal((1, 2), (ledger.Months.Closed, ledger.Months.Total));
        Assert.Equal([new DateOnly(2026, 11, 1)], ledger.Months.Open);
        Assert.Equal([-105m, -45m], ledger.Lines.Where(l => !l.Forecast).Select(l => l.Amount).Order());
        Assert.Equal([-140m, -60m], ledger.Lines.Where(l => l.Forecast).Select(l => l.Amount).Order());
        Assert.All(ledger.Lines, l => Assert.Equal("CHF", l.Currency));
        Assert.Equal(entriesBefore, await db.OwnerLedgerEntries.CountAsync());

        var elsewhere = await service.ReadAsync(supplier.Id, [property.Id], new ReportPeriod(new DateOnly(2026, 10, 1), new DateOnly(2026, 11, 30)));
        Assert.Empty(elsewhere.Lines);
        Assert.Null(elsewhere.Months);
    }

    private static ServiceRequest Intervention(Guid orgId, Guid propertyId, Guid supplierOrgId, int month, int cents) => new()
    {
        OrgId = orgId,
        PropertyId = propertyId,
        SupplierOrgId = supplierOrgId,
        Category = ServiceCategories.Maintenance,
        Status = ServiceRequestStatus.Completato,
        Payer = ServiceRequestPayer.Owner,
        Currency = "CHF",
        ScheduledStartUtc = new DateTime(2026, month, 20, 8, 0, 0, DateTimeKind.Utc),
        ScheduledEndUtc = new DateTime(2026, month, 20, 10, 0, 0, DateTimeKind.Utc),
        CompletedAt = new DateTime(2026, month, 20, 11, 0, 0, DateTimeKind.Utc),
        FinalAmountCents = cents,
    };
}
