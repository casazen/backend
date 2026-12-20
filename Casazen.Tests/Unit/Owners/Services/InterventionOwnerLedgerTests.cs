using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Options;
using Casazen.Core.ServiceRequests.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class InterventionOwnerLedgerTests
{
    private static readonly Guid OrgId = Guid.NewGuid();
    private static readonly HostScope OrgWide = new(OrgId);

    private static DateTime At(int month, int day, int hour = 9) => new(2026, month, day, hour, 0, 0, DateTimeKind.Utc);

    private static List<OwnerLedgerEntry> InterventionLines(IEnumerable<OwnerLedgerEntry> lines) =>
        [.. lines.Where(e => e.SourceType == OwnerLedgerSourceType.InterventionRequest).OrderBy(e => e.PropertyOwnerId).ThenBy(e => e.Amount)];

    [Fact]
    public async Task PostPeriod_OwnerPaidIntervention_PostsOneExpensePerShareInTheMonthOfTheWork()
    {
        var world = World.Create();
        var first = await world.OwnerAsync();
        var second = await world.OwnerAsync();
        var property = await world.CoOwnedPropertyAsync((first, 60m), (second, 40m));
        await world.MandateAsync(first);
        await world.MandateAsync(second);
        // 23:30 UTC on 31 October is 1 November in Rome: the work belongs to November.
        var request = await world.RequestAsync(property, r =>
        {
            r.ScheduledStartUtc = new DateTime(2026, 10, 31, 23, 30, 0, DateTimeKind.Utc);
            r.CompletedAt = At(11, 2);
            r.FinalAmountCents = 12000;
        });

        var october = await world.Service.PostPeriodAsync(OrgId, 2026, 10, null);
        Assert.Empty(InterventionLines(await world.LiveAsync()));
        Assert.Equal(0, october.Posted);

        var november = await world.Service.PostPeriodAsync(OrgId, 2026, 11, "auth0|admin");

        Assert.DoesNotContain(november.Issues, i => i.Blocking);
        var lines = InterventionLines(await world.LiveAsync());
        Assert.Equal(2, lines.Count);
        Assert.All(lines, e =>
        {
            Assert.Equal((OwnerLedgerEntryType.OwnerExpense, request, property, 2026, 11), (e.EntryType, e.SourceId!.Value, e.PropertyId!.Value, e.PeriodYear, e.PeriodMonth));
            Assert.Equal(new DateOnly(2026, 11, 1), e.ServiceDate);
            Assert.Equal("Intervento · Manutenzione · 01/11/2026", e.Description);
            Assert.Equal(OwnerLedgerCleaningRecharges.ReferenceOf(request), e.SourceReference);
        });
        Assert.Equal(-72m, Assert.Single(lines, e => e.PropertyOwnerId == first).Amount);
        Assert.Equal(-48m, Assert.Single(lines, e => e.PropertyOwnerId == second).Amount);

        world.Clock.Advance(TimeSpan.FromMinutes(5));
        var again = await world.Service.PostPeriodAsync(OrgId, 2026, 11, null);
        Assert.Equal((0, 0), (again.Posted, again.Reversed));
        Assert.Equal(2, InterventionLines(await world.LiveAsync()).Count);
    }

    [Fact]
    public async Task PostPeriod_AmountChangedBeforeClose_ReversesAndReplacesTheLine()
    {
        var world = World.Create();
        var owner = await world.OwnerAsync();
        var property = await world.PropertyAsync(owner);
        await world.MandateAsync(owner);
        var request = await world.RequestAsync(property, r =>
        {
            r.CompletedAt = At(10, 12);
            r.QuotedAmountCents = 8000;
        });
        await world.Service.PostPeriodAsync(OrgId, 2026, 10, null);
        Assert.Equal(-80m, Assert.Single(InterventionLines(await world.LiveAsync())).Amount);

        await world.ChangeRequestAsync(request, r => r.FinalAmountCents = 9500);
        world.Clock.Advance(TimeSpan.FromMinutes(5));
        var changed = await world.Service.PostPeriodAsync(OrgId, 2026, 10, null);

        Assert.Equal((1, 1), (changed.Posted, changed.Reversed));
        Assert.Equal(-95m, Assert.Single(InterventionLines(await world.LiveAsync())).Amount);
    }

    [Fact]
    public async Task PostPeriod_PayerNoLongerOwner_ReversesTheLine()
    {
        var world = World.Create();
        var owner = await world.OwnerAsync();
        var property = await world.PropertyAsync(owner);
        await world.MandateAsync(owner);
        var request = await world.RequestAsync(property, r =>
        {
            r.CompletedAt = At(10, 12);
            r.FinalAmountCents = 5000;
        });
        await world.Service.PostPeriodAsync(OrgId, 2026, 10, null);
        Assert.Single(InterventionLines(await world.LiveAsync()));

        await world.ChangeRequestAsync(request, r => r.Payer = ServiceRequestPayer.Agency);
        world.Clock.Advance(TimeSpan.FromMinutes(5));
        var after = await world.Service.PostPeriodAsync(OrgId, 2026, 10, null);

        Assert.Equal((0, 1), (after.Posted, after.Reversed));
        Assert.Empty(InterventionLines(await world.LiveAsync()));
        Assert.Equal(0m, await world.Db.OwnerLedgerEntries.AsNoTracking().SumAsync(e => e.Amount));
    }

    [Fact]
    public async Task PostPeriod_ClosedMonth_KeepsTheLineAndReportsTheLateChange()
    {
        var world = World.Create();
        var owner = await world.OwnerAsync();
        var property = await world.PropertyAsync(owner);
        await world.MandateAsync(owner);
        var request = await world.RequestAsync(property, r =>
        {
            r.CompletedAt = At(10, 12);
            r.FinalAmountCents = 5000;
        });
        await world.Service.PostPeriodAsync(OrgId, 2026, 10, null);
        await world.CloseAsync(owner, 2026, 10);

        await world.ChangeRequestAsync(request, r => r.FinalAmountCents = 7000);
        world.Clock.Advance(TimeSpan.FromMinutes(5));
        var after = await world.Service.PostPeriodAsync(OrgId, 2026, 10, null);

        Assert.Equal((0, 0), (after.Posted, after.Reversed));
        Assert.Equal(-50m, Assert.Single(InterventionLines(await world.LiveAsync())).Amount);
        Assert.Contains(after.Issues, i => i.Code == OwnerReadinessCodes.LateSourceAfterClose && i.SourceId == request && !i.Blocking);
    }

    [Fact]
    public async Task PostPeriod_OwnerPaidCleaning_FollowsTheMandateOnly()
    {
        var world = World.Create();
        var owner = await world.OwnerAsync();
        var property = await world.PropertyAsync(owner);
        await world.MandateAsync(owner, CleaningRechargeMode.ActualCost);
        var cleaning = await world.RequestAsync(property, r =>
        {
            r.Category = ServiceCategories.Cleaning;
            r.CompletedAt = At(10, 12);
            r.FinalAmountCents = 6000;
        });

        await world.Service.PostPeriodAsync(OrgId, 2026, 10, null);

        var lines = await world.LiveAsync();
        Assert.Empty(InterventionLines(lines));
        var charged = Assert.Single(lines, e => e.SourceId == cleaning);
        Assert.Equal((OwnerLedgerSourceType.CleaningRequest, -60m), (charged.SourceType, charged.Amount));
    }

    [Fact]
    public async Task PostPeriod_OtherPayersOrNoCommittedPrice_PostNothing()
    {
        var world = World.Create();
        var owner = await world.OwnerAsync();
        var property = await world.PropertyAsync(owner);
        await world.MandateAsync(owner);
        await world.RequestAsync(property, r =>
        {
            r.Payer = ServiceRequestPayer.Agency;
            r.CompletedAt = At(10, 12);
            r.FinalAmountCents = 5000;
        });
        await world.RequestAsync(property, r =>
        {
            r.Payer = ServiceRequestPayer.Guest;
            r.CompletedAt = At(10, 12);
            r.FinalAmountCents = 5000;
        });
        await world.RequestAsync(property, r =>
        {
            r.Status = ServiceRequestStatus.InCorso;
            r.ScheduledStartUtc = At(10, 13);
            r.QuotedAmountCents = 5000;
        });
        var estimateOnly = await world.RequestAsync(property, r =>
        {
            r.CompletedAt = At(10, 14);
            r.EstimatedAmountCents = 5000;
        });

        var result = await world.Service.PostPeriodAsync(OrgId, 2026, 10, null);

        Assert.Empty(InterventionLines(await world.LiveAsync()));
        var missing = Assert.Single(result.Issues, i => i.Code == OwnerReadinessCodes.SourceAmountMissing);
        Assert.Equal((estimateOnly, false), (missing.SourceId!.Value, missing.Blocking));
    }

    [Fact]
    public async Task PostPeriod_FlagOff_PostsNothing_AndKeepsLinesAlreadyPosted()
    {
        var world = World.Create(flagOn: false);
        var owner = await world.OwnerAsync();
        var property = await world.PropertyAsync(owner);
        await world.MandateAsync(owner);
        await world.RequestAsync(property, r =>
        {
            r.CompletedAt = At(10, 12);
            r.FinalAmountCents = 5000;
        });

        await world.Service.PostPeriodAsync(OrgId, 2026, 10, null);
        Assert.Empty(InterventionLines(await world.LiveAsync()));

        world.Flags.Set(FeatureFlags.InterventionPayer, true);
        await world.Service.PostPeriodAsync(OrgId, 2026, 10, null);
        Assert.Single(InterventionLines(await world.LiveAsync()));

        world.Flags.Set(FeatureFlags.InterventionPayer, false);
        world.Clock.Advance(TimeSpan.FromMinutes(5));
        var off = await world.Service.PostPeriodAsync(OrgId, 2026, 10, null);
        Assert.Equal(0, off.Reversed);
        Assert.Single(InterventionLines(await world.LiveAsync()));
    }

    [Fact]
    public async Task PostPeriod_NoMandateInForce_HoldsTheStatementBack()
    {
        var world = World.Create();
        var owner = await world.OwnerAsync();
        var property = await world.PropertyAsync(owner);
        var request = await world.RequestAsync(property, r =>
        {
            r.CompletedAt = At(10, 12);
            r.FinalAmountCents = 5000;
        });

        var result = await world.Service.PostPeriodAsync(OrgId, 2026, 10, null);

        Assert.Empty(InterventionLines(await world.LiveAsync()));
        Assert.Contains(result.Issues, i => i.Code == OwnerReadinessCodes.MandateMissingForStay && i.SourceId == request && i.Blocking);
    }

    private sealed class World
    {
        private World(AppDbContext db, bool flagOn)
        {
            Db = db;
            Clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
            Flags = flagOn ? new TestFeatureFlags(FeatureFlags.InterventionPayer) : new TestFeatureFlags();
            var options = Microsoft.Extensions.Options.Options.Create(new OwnerAccountingOptions());
            Fiscal = new OwnerFiscalProfileService(db, Clock, NullLogger<OwnerFiscalProfileService>.Instance);
            Service = new OwnerAccountingService(
                db,
                Fiscal,
                Clock,
                NullLogger<OwnerAccountingService>.Instance,
                options,
                cleaningCosts: new CleaningCostSource(db),
                featureFlags: Flags);
            Mandates = new OwnerMandateService(db, Clock, options, NullLogger<OwnerMandateService>.Instance);
        }

        public AppDbContext Db { get; }

        public FakeTimeProvider Clock { get; }

        public TestFeatureFlags Flags { get; }

        public OwnerFiscalProfileService Fiscal { get; }

        public OwnerAccountingService Service { get; }

        public OwnerMandateService Mandates { get; }

        public static World Create(bool flagOn = true) => new(
            new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"InterventionLedger_{Guid.NewGuid()}").Options,
                new InterventionLedgerTenant(),
                TestDataProtection.Shared),
            flagOn);

        public async Task<Guid> OwnerAsync()
        {
            var owner = new PropertyOwner { OrgId = OrgId, FirstName = "TEST", LastName = "Proprietario", Email = $"{Guid.NewGuid():N}@example.com" };
            Db.PropertyOwners.Add(owner);
            await Db.SaveChangesAsync();

            var policy = (await Fiscal.ListPoliciesAsync(OrgId)).FirstOrDefault();
            if (policy is null)
            {
                policy = await Fiscal.CreatePolicyAsync(OrgId, new OwnerAccountingPolicyCommand
                {
                    Jurisdiction = "CH",
                    RuleCode = "TEST-CH",
                    Version = "1",
                    ValidFrom = new DateOnly(2026, 1, 1),
                    SourceUrl = "https://example.com/test-rule",
                    SourceSha256 = new string('d', 64),
                    Parameters = new OwnerAccountingRuleParameters { WithholdingApplies = false, Rounding = "half_even", RetentionYears = 10 },
                }, null);
                await Fiscal.ApprovePolicyAsync(OrgId, policy.Id, "TEST Commercialista", null);
            }

            await Fiscal.SaveProfileAsync(OrgId, owner.Id, new OwnerFiscalProfileCommand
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
            return owner.Id;
        }

        public Task<Guid> PropertyAsync(Guid owner) => CoOwnedPropertyAsync((owner, 100m));

        public async Task<Guid> CoOwnedPropertyAsync(params (Guid Owner, decimal Share)[] shares)
        {
            var property = new Property { OrgId = OrgId, OwnerId = "auth0|agency", Name = "TEST Casa Lago", Address = "Via 1", City = "Lugano", Currency = "CHF" };
            Db.Properties.Add(property);
            foreach (var (owner, share) in shares)
            {
                Db.PropertyOwnerships.Add(new PropertyOwnership
                {
                    OrgId = OrgId,
                    PropertyId = property.Id,
                    PropertyOwnerId = owner,
                    SharePercent = share,
                    OwnershipStart = new DateTime(2026, 1, 1),
                });
            }

            await Db.SaveChangesAsync();
            return property.Id;
        }

        public Task<OwnerMandate> MandateAsync(Guid owner, CleaningRechargeMode mode = CleaningRechargeMode.FlatRate) =>
            Mandates.CreateVersionAsync(
                OrgWide,
                owner,
                new OwnerMandateCommand { ValidFrom = new DateOnly(2026, 1, 1), CommissionPercent = 0m, CleaningRechargeMode = mode },
                null);

        public async Task<Guid> RequestAsync(Guid property, Action<ServiceRequest> change)
        {
            var request = new ServiceRequest
            {
                OrgId = OrgId,
                PropertyId = property,
                SupplierOrgId = Guid.NewGuid(),
                RentalContext = ServiceRequestRentalContext.ShortRent,
                Category = ServiceCategories.Maintenance,
                Status = ServiceRequestStatus.Completato,
                Payer = ServiceRequestPayer.Owner,
                Currency = "CHF",
                CreatedAt = At(9, 1),
                UpdatedAt = At(9, 1),
            };
            change(request);
            Db.ServiceRequests.Add(request);
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
            return request.Id;
        }

        public async Task ChangeRequestAsync(Guid requestId, Action<ServiceRequest> change)
        {
            var request = await Db.ServiceRequests.SingleAsync(r => r.Id == requestId);
            change(request);
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
        }

        public async Task CloseAsync(Guid owner, int year, int month)
        {
            Db.OwnerClosePeriods.Add(new OwnerClosePeriod
            {
                OrgId = OrgId,
                PropertyOwnerId = owner,
                PeriodYear = year,
                PeriodMonth = month,
                Status = OwnerClosePeriodStatus.Closed,
                ClosedAt = Clock.GetUtcNow().UtcDateTime,
                CreatedAt = Clock.GetUtcNow().UtcDateTime,
                UpdatedAt = Clock.GetUtcNow().UtcDateTime,
            });
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
        }

        public async Task<List<OwnerLedgerEntry>> LiveAsync()
        {
            var all = await Db.OwnerLedgerEntries.AsNoTracking().ToListAsync();
            var reversed = all.Where(e => e.ReversesEntryId is not null).Select(e => e.ReversesEntryId!.Value).ToHashSet();
            return all.Where(e => e.ReversesEntryId is null && !reversed.Contains(e.Id)).ToList();
        }
    }
}

file sealed class InterventionLedgerTenant : ITenantContext
{
    public Guid? OrgId => null;

    public bool FilterEnabled => false;
}
