using Casazen.Core.Authorization;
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

namespace Casazen.Tests.Integration;

public class InterventionOwnerLedgerPostgresTests
{
    [PostgresFact]
    public async Task PostPeriod_OnPostgres_OwnerPaidInterventionIsOneLinePerShare_UntilThePayerChanges()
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

        var request = new ServiceRequest
        {
            OrgId = host.Id,
            PropertyId = property.Id,
            SupplierOrgId = supplier.Id,
            Category = ServiceCategories.Maintenance,
            Status = ServiceRequestStatus.Completato,
            Payer = ServiceRequestPayer.Owner,
            Currency = "CHF",
            ScheduledStartUtc = new DateTime(2026, 10, 20, 8, 0, 0, DateTimeKind.Utc),
            ScheduledEndUtc = new DateTime(2026, 10, 20, 10, 0, 0, DateTimeKind.Utc),
            CompletedAt = new DateTime(2026, 10, 20, 11, 0, 0, DateTimeKind.Utc),
            FinalAmountCents = 15000,
        };
        db.ServiceRequests.Add(request);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var first = await service.PostPeriodAsync(host.Id, 2026, 10, null);
        clock.Advance(TimeSpan.FromMinutes(5));
        var again = await service.PostPeriodAsync(host.Id, 2026, 10, null);

        Assert.Equal((2, 0, 0), (first.Posted, again.Posted, again.Reversed));
        var lines = await db.OwnerLedgerEntries.AsNoTracking()
            .Where(e => e.OrgId == host.Id && e.SourceType == OwnerLedgerSourceType.InterventionRequest)
            .ToListAsync();
        Assert.Equal(-105m, Assert.Single(lines, e => e.PropertyOwnerId == owners[0]).Amount);
        Assert.Equal(-45m, Assert.Single(lines, e => e.PropertyOwnerId == owners[1]).Amount);
        Assert.All(lines, e => Assert.Equal((OwnerLedgerEntryType.OwnerExpense, request.Id, 10), (e.EntryType, e.SourceId!.Value, e.PeriodMonth)));

        var stored = await db.ServiceRequests.SingleAsync(r => r.Id == request.Id);
        stored.Payer = ServiceRequestPayer.Agency;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        clock.Advance(TimeSpan.FromMinutes(5));
        var after = await service.PostPeriodAsync(host.Id, 2026, 10, null);

        Assert.Equal((0, 2), (after.Posted, after.Reversed));
        Assert.Equal(0m, await db.OwnerLedgerEntries.AsNoTracking()
            .Where(e => e.OrgId == host.Id && e.SourceType == OwnerLedgerSourceType.InterventionRequest)
            .SumAsync(e => e.Amount));
    }
}
