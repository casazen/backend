using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Features;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public class CommercialAddons2026PostgresTests
{
    private static readonly DateTime January = new(2027, 1, 15, 10, 0, 0, DateTimeKind.Utc);

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private static async Task<OrgEntity> SeedOrgAsync(AppDbContext db, bool commercial = true, int catalog = CommercialCatalogs.Addons2026, bool agency = false)
    {
        var org = new OrgEntity
        {
            Slug = $"addons-{Guid.NewGuid():N}",
            Name = "Add-on org",
            IsAgency = agency,
            CommercialCatalog = catalog,
            CommercialSignupJson = commercial ? new CommercialSignup { PlanTier = "Pro", Addons = ["ai"] }.Serialize() : null,
            CommercialPaymentConfirmed = commercial,
            CommercialPaidAddonsJson = commercial ? """["ai"]""" : null,
            SubscriptionStatus = SubscriptionStatus.Active,
            PlanTier = PlanTier.Pro,
            StripeCustomerId = $"cus_{Guid.NewGuid():N}",
        };
        db.Orgs.Add(org);
        await db.SaveChangesAsync();
        return org;
    }

    [Fact]
    public void BaseAiTopUp_RequiresADedicatedConfiguredOneOffPrice()
    {
        var config = Config(("Billing:Base31:Prices:ai-topup", "price_ai_credit"), ("Stripe:SecretKey", "test"));
        Assert.Null(OrgAiCreditService.BaseTopUpPrice(config));
        config["Features:Base31Checkout"] = "true";
        Assert.Equal("price_ai_credit", OrgAiCreditService.BaseTopUpPrice(config));
        config["Billing:Base31:Prices:sdi-topup"] = "price_ai_credit";
        Assert.Null(OrgAiCreditService.BaseTopUpPrice(config));
        var price = new Stripe.Price
        {
            Type = "one_time",
            Currency = "eur",
            UnitAmountDecimal = 300,
            TaxBehavior = "exclusive",
            BillingScheme = "per_unit",
            Active = true,
        };
        Assert.True(StripeBillingService.ValidBaseAiTopUpPrice(price));
        price.UnitAmountDecimal = 299;
        Assert.False(StripeBillingService.ValidBaseAiTopUpPrice(price));
        price.UnitAmountDecimal = 300;
        price.Type = "recurring";
        Assert.False(StripeBillingService.ValidBaseAiTopUpPrice(price));
    }

    [PostgresFact]
    public async Task BaseAiCredit_RespectsTheFixedAllowanceAndRejectsAnUnmeteredCall()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = await SeedOrgAsync(db, catalog: CommercialCatalogs.Base31);
        org.PlanTier = PlanTier.Starter;
        org.CommercialRoomAllowance = 1;
        await db.SaveChangesAsync();
        var clock = new FakeTimeProvider(January);
        var config = Config(("Billing:AiCredit:MonthlyTokens", "111"), ("Billing:AiCredit:TopUpTokens", "22"));
        var credit = new OrgAiCreditService(db, config, clock);
        var guard = new OrgAiCreditBudgetGuard(new PlatformAiBudgetGuard(db, clock, NullLogger<PlatformAiBudgetGuard>.Instance), credit, db, new ConfigurationFeatureFlags(config));
        using var scope = AiCreditScope.Enter(org.Id);
        await Assert.ThrowsAsync<AiCreditExhaustedException>(() => guard.ReserveAsync(1));
        Assert.Equal(1_000_000, OrgAiCreditService.TopUpTokens(config, org.CommercialCatalog));
        Assert.Equal(22, OrgAiCreditService.TopUpTokens(config, CommercialCatalogs.NativeIdentification));
        Assert.True(await credit.TryReserveAsync(org.Id, credit.CurrentPeriod(), 2_000_000));
        Assert.False(await credit.TryReserveAsync(org.Id, credit.CurrentPeriod(), 1));
        Assert.True(await credit.AddTopUpAsync(org.Id, "cs_base", 1_000_000));
        Assert.False(await credit.AddTopUpAsync(org.Id, "cs_base", 1_000_000));
        Assert.Equal(1_000_000, (await credit.GetAsync(org.Id)).RemainingTokens);
    }

    [PostgresFact]
    public async Task AiCredit_RenewsEveryMonth_WithoutCarryingOverWhatIsLeft()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = await SeedOrgAsync(db);
        var clock = new FakeTimeProvider(January);
        var credit = new OrgAiCreditService(db, Config(), clock);

        Assert.True(await credit.TryReserveAsync(org.Id, credit.CurrentPeriod(), 1_500_000));
        Assert.False(await credit.TryReserveAsync(org.Id, credit.CurrentPeriod(), 600_000));
        var january = await credit.GetAsync(org.Id);
        Assert.Equal(new DateOnly(2027, 1, 1), january.Period);
        Assert.Equal(2_000_000, january.IncludedTokens);
        Assert.Equal(500_000, january.RemainingTokens);

        clock.SetUtcNow(January.AddMonths(1));
        var february = await credit.GetAsync(org.Id);
        Assert.Equal(new DateOnly(2027, 2, 1), february.Period);
        Assert.Equal(2_000_000, february.RemainingTokens);
        Assert.False(await credit.TryReserveAsync(org.Id, credit.CurrentPeriod(), 2_000_001));
        Assert.True(await credit.TryReserveAsync(org.Id, credit.CurrentPeriod(), 2_000_000));
    }

    [PostgresFact]
    public async Task AiCredit_TopUp_AddsOncePerCheckoutSession_AndOnlyToTheMonthItWasBought()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = await SeedOrgAsync(db);
        var clock = new FakeTimeProvider(January);
        var credit = new OrgAiCreditService(db, Config(("Billing:AiCredit:MonthlyTokens", "100")), clock);

        Assert.True(await credit.TryReserveAsync(org.Id, credit.CurrentPeriod(), 100));
        Assert.True(await credit.AddTopUpAsync(org.Id, "cs_1", 1_000_000));
        Assert.False(await credit.AddTopUpAsync(org.Id, "cs_1", 1_000_000));
        var status = await credit.GetAsync(org.Id);
        Assert.Equal(1_000_000, status.TopUpTokens);
        Assert.Equal(1_000_000, status.RemainingTokens);
        Assert.True(await credit.TryReserveAsync(org.Id, credit.CurrentPeriod(), 1_000_000));

        clock.SetUtcNow(January.AddMonths(1));
        Assert.Equal(0, (await credit.GetAsync(org.Id)).TopUpTokens);
    }

    [PostgresFact]
    public async Task AiCredit_TopUpBeforeAnyUse_CreatesTheMonthWithItsCredit()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = await SeedOrgAsync(db);
        var credit = new OrgAiCreditService(db, Config(), new FakeTimeProvider(January));
        Assert.True(await credit.AddTopUpAsync(org.Id, "cs_first", 1_000_000));
        Assert.Equal(3_000_000, (await credit.GetAsync(org.Id)).RemainingTokens);
    }

    [PostgresFact]
    public async Task SupplierCredit_ConcurrentReservationsShareOneAllowance_AndCancellationBlocksNewCalls()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var supplier = await SeedOrgAsync(db, commercial: false);
        supplier.OrgType = OrgType.Supplier;
        supplier.IsActive = true;
        supplier.CommercialPaymentConfirmed = true;
        supplier.CommercialPaidAddonsJson = """["supplier_smart","supplier_ai"]""";
        await db.SaveChangesAsync();
        var clock = new FakeTimeProvider(January);
        var config = Config(("Features:AiTokenCredit", "true"));
        var credit = new OrgAiCreditService(db, config, clock);
        var platform = new PlatformAiBudgetGuard(db, clock, NullLogger<PlatformAiBudgetGuard>.Instance);
        var guard = new OrgAiCreditBudgetGuard(platform, credit, db, new ConfigurationFeatureFlags(config));
        using var scope = AiCreditScope.Enter(supplier.Id);
        var reserved = await guard.ReserveAsync(1000);
        Assert.Equal(supplier.Id, reserved.Credit?.OrgId);
        await guard.SettleAsync(reserved, 500);
        async Task<bool> ReserveAsync()
        {
            await using var other = database.CreateContext();
            return await new OrgAiCreditService(other, config, clock).TryReserveAsync(supplier.Id, credit.CurrentPeriod(), 1_000_000);
        }
        var results = await Task.WhenAll(ReserveAsync(), ReserveAsync());
        Assert.Single(results, success => success);
        Assert.Equal(999_500, (await credit.GetAsync(supplier.Id)).RemainingTokens);
        supplier.SubscriptionStatus = SubscriptionStatus.Canceled;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<AiCreditExhaustedException>(() => guard.ReserveAsync(10));
    }

    [PostgresFact]
    public async Task Guard_AiAddonCall_UsesTheOrgCredit_AndRefusesWhenItIsUsedUp()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = await SeedOrgAsync(db);
        var clock = new FakeTimeProvider(January);
        var config = Config(("Features:AiTokenCredit", "true"), ("Billing:AiCredit:MonthlyTokens", "1000"));
        var credit = new OrgAiCreditService(db, config, clock);
        var platform = new PlatformAiBudgetGuard(db, clock, NullLogger<PlatformAiBudgetGuard>.Instance);
        var guard = new OrgAiCreditBudgetGuard(platform, credit, db, new ConfigurationFeatureFlags(config));

        AiCreditScope.Enter(org.Id);
        try
        {
            var reservation = await guard.ReserveAsync(800);
            Assert.NotNull(reservation.Credit);
            await guard.SettleAsync(reservation, 300);
            Assert.Equal(700, (await credit.GetAsync(org.Id)).RemainingTokens);

            await Assert.ThrowsAsync<AiCreditExhaustedException>(() => guard.ReserveAsync(701));
            var platformUsed = await db.PlatformAiBudgets.AsNoTracking().SumAsync(b => b.TokensUsedThisMonth);
            Assert.Equal(300, platformUsed);
        }
        finally
        {
            AiCreditScope.Clear();
        }
    }

    [PostgresFact]
    public async Task Guard_LeavesCallsOutsideTheAiAddonAndOrgsOutsideTheOffer_ToThePlatformBudget()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var legacy = await SeedOrgAsync(db, commercial: false);
        var clock = new FakeTimeProvider(January);
        var config = Config(("Features:AiTokenCredit", "true"), ("Billing:AiCredit:MonthlyTokens", "10"));
        var credit = new OrgAiCreditService(db, config, clock);
        var guard = new OrgAiCreditBudgetGuard(new PlatformAiBudgetGuard(db, clock, NullLogger<PlatformAiBudgetGuard>.Instance), credit, db, new ConfigurationFeatureFlags(config));

        AiCreditScope.Clear();
        Assert.Null((await guard.ReserveAsync(500)).Credit);
        AiCreditScope.Enter(legacy.Id);
        try
        {
            Assert.Null((await guard.ReserveAsync(500)).Credit);
        }
        finally
        {
            AiCreditScope.Clear();
        }
        Assert.Equal(0, await db.Database.SqlQuery<int>($"""SELECT count(*)::integer AS "Value" FROM "OrgAiCredits" """).SingleAsync());
    }

    [PostgresFact]
    public async Task Guard_EarlierOfferWithPaidAi_UsesTheCreditOnlyWithPreviousOfferAiCredit()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = await SeedOrgAsync(db, commercial: false);
        var tracked = await db.Orgs.FirstAsync(o => o.Id == org.Id);
        tracked.CommercialPaidAddonsJson = """["ai","sdi"]""";
        await db.SaveChangesAsync();
        var clock = new FakeTimeProvider(January);
        var config = Config(("Features:AiTokenCredit", "true"), ("Billing:AiCredit:MonthlyTokens", "1000"));
        var credit = new OrgAiCreditService(db, config, clock);
        var guard = new OrgAiCreditBudgetGuard(new PlatformAiBudgetGuard(db, clock, NullLogger<PlatformAiBudgetGuard>.Instance), credit, db, new ConfigurationFeatureFlags(config));

        AiCreditScope.Enter(org.Id);
        try
        {
            Assert.Null((await guard.ReserveAsync(2000)).Credit);
            config["Features:PreviousOfferAiCredit"] = "true";
            Assert.NotNull((await guard.ReserveAsync(800)).Credit);
            await Assert.ThrowsAsync<AiCreditExhaustedException>(() => guard.ReserveAsync(201));
        }
        finally
        {
            AiCreditScope.Clear();
        }
    }

    [PostgresFact]
    public async Task LegacySdi_CountsOnceWithoutBillingAutomaticExcess()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = await SeedOrgAsync(db);
        var config = Config(("Features:SdiSendMetering", "true"), ("Billing:Sdi:IncludedMonthlySends", "2"));
        var id = Guid.NewGuid();
        Assert.Equal(1, await SdiSendUsage.RecordAsync(db, org.Id, id, January, default));
        Assert.Equal(0, await SdiSendUsage.RecordAsync(db, org.Id, id, January, default));
        await SdiSendUsage.RecordAsync(db, org.Id, Guid.NewGuid(), January, default);
        await SdiSendUsage.RecordAsync(db, org.Id, Guid.NewGuid(), January, default);
        var month = await SdiSendUsage.MonthAsync(db, config, org.Id, new DateOnly(2027, 1, 1), default);
        Assert.Equal((3, 2, 1), (month.Sent, month.Included, month.Excess));
        var stripe = new Mock<IStripeBillingService>();
        await new CommercialUsageJob(db, stripe.Object, config, NullLogger<CommercialUsageJob>.Instance).ExecuteAsync(default);
        stripe.VerifyNoOtherCalls();
    }

    [PostgresFact]
    public async Task ChannelManager_PerPropertyQuantity_FollowsTheBilledProperties()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = await SeedOrgAsync(db);
        var tracked = await db.Orgs.FirstAsync(o => o.Id == org.Id);
        tracked.CommercialPaidAddonsJson = """["channels"]""";
        tracked.SubscriptionId = "sub_channels";
        for (var i = 0; i < 4; i++)
            db.Properties.Add(new Property { OrgId = org.Id, OwnerId = "host", Name = $"Unit {i}", Bedrooms = 1, Address = $"Street {i + 1}", IsActive = true, IsPaused = i == 3 });
        await db.SaveChangesAsync();

        var config = Config(("Billing:OwnerAddons:channels:PriceId", "price_channels"), ("Billing:OwnerAddons:channels:PerPropertyPriceId", "price_channels_property"));
        var stripe = new Mock<IStripeBillingService>();
        await new CommercialUsageJob(db, stripe.Object, config, NullLogger<CommercialUsageJob>.Instance)
            .ExecuteAsync(default);
        stripe.Verify(s => s.SetSubscriptionItemQuantityAsync("sub_channels", "price_channels_property", 3, It.IsAny<CancellationToken>()), Times.Once);
    }

    [PostgresFact]
    public async Task ChannelManager_PerPropertyItem_IsRemovedWhenTheAddonIsNoLongerPaid()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = await SeedOrgAsync(db);
        var tracked = await db.Orgs.FirstAsync(o => o.Id == org.Id);
        tracked.CommercialSignupJson = new CommercialSignup { PlanTier = "Pro", Addons = [CommercialAddon.Channels] }.Serialize();
        tracked.CommercialPaidAddonsJson = """["ai"]""";
        tracked.SubscriptionId = "sub_channels_removed";
        await db.SaveChangesAsync();

        var config = Config(("Billing:OwnerAddons:channels:PriceId", "price_channels"), ("Billing:OwnerAddons:channels:PerPropertyPriceId", "price_channels_property"));
        var stripe = new Mock<IStripeBillingService>();
        await new CommercialUsageJob(db, stripe.Object, config, NullLogger<CommercialUsageJob>.Instance)
            .ExecuteAsync(default);
        stripe.Verify(s => s.SetSubscriptionItemQuantityAsync("sub_channels_removed", "price_channels_property", 0, It.IsAny<CancellationToken>()), Times.Once);
    }

    [PostgresFact]
    public async Task ChannelManager_LegacyOrgs_AreNotBilledPerProperty()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = await SeedOrgAsync(db, catalog: CommercialCatalogs.Legacy);
        var tracked = await db.Orgs.FirstAsync(o => o.Id == org.Id);
        tracked.CommercialPaidAddonsJson = """["channels"]""";
        tracked.SubscriptionId = "sub_legacy_channels";
        await db.SaveChangesAsync();
        var config = Config(("Billing:OwnerAddons:channels:PerPropertyPriceId", "price_channels_property"));
        var stripe = new Mock<IStripeBillingService>();
        await new CommercialUsageJob(db, stripe.Object, config, NullLogger<CommercialUsageJob>.Instance)
            .ExecuteAsync(default);
        stripe.VerifyNoOtherCalls();
    }

    [PostgresTheory]
    [InlineData(CommercialCatalogs.Addons2026, 10)]
    [InlineData(CommercialCatalogs.Legacy, 3)]
    public async Task Agency_NewOffer_PaysThePlanForAtLeastTenProperties(int catalog, int billedBase)
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = await SeedOrgAsync(db, catalog: catalog, agency: true);
        var start = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var baseEvent = AgencyUsagePricing.EventName(AgencyUsagePricing.Base);
        var channelsEvent = AgencyUsagePricing.EventName("revenue");
        var events = new[] { baseEvent, channelsEvent };
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AgencyUsageContracts" ("SubscriptionId","OrgId","CustomerId","Events","StartedAt")
            VALUES ('sub-min',{org.Id},'cus-min',{events},{start});
            INSERT INTO "AgencyUnitActivity" ("OrgId","PropertyId","StartedAt")
            SELECT {org.Id}, gen_random_uuid(), {start} FROM generate_series(1,3);
            """);
        var stripe = new Mock<IStripeBillingService>();
        await new AgencyUsageJob(db, stripe.Object, new FakeTimeProvider(start.AddHours(1)), NullLogger<AgencyUsageJob>.Instance).ExecuteAsync(default);
        stripe.Verify(s => s.ReportAgencyUnitsAsync("cus-min", baseEvent, billedBase, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        stripe.Verify(s => s.ReportAgencyUnitsAsync("cus-min", channelsEvent, 3, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
