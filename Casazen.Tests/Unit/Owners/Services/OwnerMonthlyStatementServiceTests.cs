using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Multitenancy;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Owners.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Casazen.Tests.Unit.Services.OwnerMonthEndWorld;

namespace Casazen.Tests.Unit.Owners.Services;

public class OwnerMonthlyStatementServiceTests
{
    [Fact]
    public async Task GetStatementAsync_OpenMonth_OneStatementAcrossAllPropertiesWithTheNetOfEachStay()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var owner = await world.OwnerAsync();
        await world.MandateAsync(owner, 20m);
        var lake = await world.PropertyAsync("CHF", (owner, 100m));
        var hill = await world.PropertyAsync("CHF", (owner, 100m));
        var first = await world.StayAsync(lake, BookingSource.BookingCom, 500m, Day(10, 10), Day(10, 13), touristTax: 6m, otaCommission: 75m);
        var second = await world.StayAsync(hill, BookingSource.Direct, 300m, Day(10, 20), Day(10, 22));

        var statement = await world.Service.GetStatementAsync(world.OrgId, owner, 2026, 10, OwnerStatementAudience.Agency);

        Assert.Equal(OwnerNetStatus.Estimate, statement.Status);
        Assert.Equal(2, statement.Properties.Count);
        foreach (var (property, stay) in new[] { (lake, first), (hill, second) })
        {
            var section = Assert.Single(statement.Properties, p => p.PropertyId == property);
            var row = Assert.Single(section.Bookings);
            var net = (await world.Service.GetAsync(world.OrgId, stay))!;
            Assert.Equal(net.Owners.Single().Net, row.Net);
            Assert.Equal(row.Net, Assert.Single(section.Totals).OwnerNet);
        }

        var totals = Assert.Single(statement.Totals);
        Assert.Equal("CHF", totals.Currency);
        Assert.Equal(statement.Properties.Sum(p => p.Totals.Single().OwnerNet), totals.OwnerNet);
        Assert.Equal(800m, totals.Stay);
        Assert.Equal(0m, totals.Withholding);
        Assert.Empty(statement.Transfers);
        Assert.Empty(statement.Saldo);
        Assert.Equal(5, statement.Nights.Booked);
        Assert.Equal(62, statement.Nights.Available);
    }

    [Fact]
    public async Task GetStatementAsync_PublishedMonth_IsFinalWithTheSameNet()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, _) = await OwnerWithAStayAsync(world);
        var estimate = await world.Service.GetStatementAsync(world.OrgId, owner, 2026, 10, OwnerStatementAudience.Agency);
        foreach (var action in new[] { OwnerBulkAction.Post, OwnerBulkAction.Generate, OwnerBulkAction.Approve, OwnerBulkAction.Publish })
            Assert.All(await world.BulkAsync(action, owner), r => Assert.True(r.Ok, $"{action}: {r.Code}"));

        var final = await world.Service.GetStatementAsync(world.OrgId, owner, 2026, 10, OwnerStatementAudience.Agency);

        Assert.Equal(OwnerNetStatus.Final, final.Status);
        Assert.Equal(estimate.Totals, final.Totals);
    }

    [Fact]
    public async Task GetStatementAsync_OwnStays_AreApartFromTheRentedNights()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property) = await OwnerWithAStayAsync(world);
        world.Db.OwnerStayRequests.Add(new OwnerStayRequest
        {
            OrgId = world.OrgId,
            PropertyId = property,
            PropertyOwnerId = owner,
            RequestedByOwnerUserId = Guid.NewGuid(),
            StartDate = new DateOnly(2026, 10, 20),
            EndDate = new DateOnly(2026, 10, 24),
            Nights = 4,
            Status = OwnerStayStatus.Approved,
            CreatedAt = Day(10, 1),
            UpdatedAt = Day(10, 1),
        });
        await world.Db.SaveChangesAsync();

        var statement = await world.Service.GetStatementAsync(world.OrgId, owner, 2026, 10, OwnerStatementAudience.Owner);

        var section = Assert.Single(statement.Properties);
        Assert.Equal(3, section.Nights.Booked);
        Assert.Equal(4, section.Nights.OwnStays);
        Assert.Equal(OwnerMonthlyStatementRules.Occupancy(3, 31), section.Nights.Occupancy);
        Assert.Equal(4, Assert.Single(statement.OwnStays).NightsInPeriod);
    }

    [Fact]
    public async Task GetStatementAsync_Correction_TheOwnerReadsTheAmountWithoutTheReason()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, _) = await OwnerWithAStayAsync(world);
        await world.Service.PostCorrectionAsync(world.OrgId, new OwnerCorrectionCommand
        {
            OwnerId = owner,
            Amount = -25m,
            Currency = "CHF",
            Date = new DateOnly(2026, 10, 28),
            Description = "Nota interna TEST",
        }, "auth0|agency");

        var agency = await world.Service.GetStatementAsync(world.OrgId, owner, 2026, 10, OwnerStatementAudience.Agency);
        var forOwner = await world.Service.GetStatementAsync(world.OrgId, owner, 2026, 10, OwnerStatementAudience.Owner);

        Assert.Equal("Nota interna TEST", Assert.Single(agency.OwnerLines).Description);
        var line = Assert.Single(forOwner.OwnerLines);
        Assert.Equal(OwnerMonthlyLineKind.Correction, line.Kind);
        Assert.Equal(-25m, line.Amount);
        Assert.Null(line.Description);
        Assert.Equal(agency.Totals, forOwner.Totals);
        Assert.Equal(-25m, Assert.Single(agency.Totals).Adjustments);
    }

    [Fact]
    public async Task GetStatementAsync_NarrowedToGrantedProperties_HidesTheOthers()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, lake) = await OwnerWithAStayAsync(world);
        var hill = await world.PropertyAsync("CHF", (owner, 100m));
        await world.StayAsync(hill, BookingSource.Direct, 300m, Day(10, 20), Day(10, 22));

        var statement = await world.Service.GetStatementAsync(world.OrgId, owner, 2026, 10, OwnerStatementAudience.Owner, new OwnerStatementView([lake], [lake]));

        Assert.Equal(lake, Assert.Single(statement.Properties).PropertyId);
        Assert.Equal(500m, Assert.Single(statement.Totals).Stay);
    }

    [Fact]
    public async Task GetStatementAsync_OwnerOfAnotherOrg_IsNotFound()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var other = await OwnerMonthEndWorld.CreateAsync(sameDatabaseAs: world);
        var (owner, _) = await OwnerWithAStayAsync(world);

        await Assert.ThrowsAsync<NotFoundException>(() => other.Service.GetStatementAsync(other.OrgId, owner, 2026, 10, OwnerStatementAudience.Agency));
    }

    [Fact]
    public async Task Transfers_AreTheSaldoOfTheirMonth_AndTheScheduleTotalsEachCurrencyApart()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, _) = await OwnerWithAStayAsync(world);
        var october = await VersionRowAsync(world, owner, 10, "CHF");
        var paid = await PayoutAsync(world, owner, october, new DateOnly(2026, 11, 2), "CHF", 400m, 80m);
        var upcoming = await PayoutAsync(world, owner, october, new DateOnly(2026, 11, 3), "CHF", 100m, 0m);
        await PayoutAsync(world, owner, october, new DateOnly(2026, 11, 4), "CHF", 999m, 0m, OwnerPayoutStatus.Reversed);
        var euro = await PayoutAsync(world, owner, await VersionRowAsync(world, owner, 9, "EUR"), new DateOnly(2026, 10, 5), "EUR", 50m, 0m);
        await BatchAsync(world, owner, paid, WireBatchStatus.Paid, new DateOnly(2026, 11, 2));
        await BatchAsync(world, owner, upcoming, WireBatchStatus.Generated, new DateOnly(2026, 11, 20));

        var statement = await world.Service.GetStatementAsync(world.OrgId, owner, 2026, 10, OwnerStatementAudience.Agency);
        var schedule = await world.Service.GetPayoutScheduleAsync(world.OrgId, new DateOnly(2026, 10, 1), new DateOnly(2026, 11, 30), null);

        Assert.Equal([paid, upcoming], statement.Transfers.Select(t => t.PayoutId));
        Assert.Equal([OwnerTransferState.Paid, OwnerTransferState.Scheduled], statement.Transfers.Select(t => t.State));
        Assert.Equal(new OwnerMonthlyAmount("CHF", 420m), Assert.Single(statement.Saldo));
        Assert.Equal(80m, Assert.Single(statement.Totals).Withholding);

        Assert.Equal([euro, paid, upcoming], schedule.Rows.Select(r => r.PayoutId));
        var upcomingRow = Assert.Single(schedule.Rows, r => r.Upcoming);
        Assert.Equal((upcoming, new DateOnly(2026, 11, 20)), (upcomingRow.PayoutId, upcomingRow.Date));
        Assert.Equal(
            [new OwnerPayoutScheduleTotals("CHF", 100m, 320m, 1, 1), new OwnerPayoutScheduleTotals("EUR", 0m, 50m, 0, 1)],
            schedule.Totals);
    }

    [Fact]
    public async Task GetPayoutScheduleAsync_RangeTooLong_IsRefused()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();

        var error = await Assert.ThrowsAsync<DomainRuleException>(() =>
            world.Service.GetPayoutScheduleAsync(world.OrgId, new DateOnly(2026, 1, 1), new DateOnly(2027, 6, 1), null));

        Assert.Equal(OwnerMonthlyStatementRules.ScheduleInvalid, error.Code);
    }

    [Fact]
    public async Task GetPropertyBalancesAsync_SumsThePostedLedgerPerPropertyAndCurrency()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property) = await OwnerWithAStayAsync(world);
        Assert.All(await world.BulkAsync(OwnerBulkAction.Post, owner), r => Assert.True(r.Ok, r.Code));
        var posted = world.Db.OwnerLedgerEntries.Where(e => e.PropertyOwnerId == owner && e.EntryType != OwnerLedgerEntryType.ChannelFeeBorneByAgency).Sum(e => e.Amount);
        await world.Service.PostCorrectionAsync(world.OrgId, new OwnerCorrectionCommand
        {
            OwnerId = owner,
            Amount = -10m,
            Currency = "CHF",
            Date = new DateOnly(2026, 10, 28),
            Description = "Rettifica TEST",
        }, "auth0|agency");
        var stranger = await OwnerMonthEndWorld.CreateAsync(sameDatabaseAs: world);

        var balances = await world.Service.GetPropertyBalancesAsync(world.OrgId, owner);

        Assert.Equal(posted, Assert.Single(balances, b => b.PropertyId == property).Balance);
        var unassigned = Assert.Single(balances, b => b.PropertyId is null);
        Assert.Equal(-10m, unassigned.Balance);
        Assert.All(balances, b => Assert.Equal("CHF", b.Currency));
        Assert.Empty(await stranger.Service.GetPropertyBalancesAsync(stranger.OrgId, null));
    }

    [Fact]
    public async Task PortalGetAsync_ReadsEachReachedAgencyAsTheOwner()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property) = await OwnerWithAStayAsync(world);
        var services = new ServiceCollection();
        services.AddScoped<IBackgroundTenantScope, NoTenantScope>();
        services.AddSingleton<IOwnerMonthlyStatementService>(world.Service);
        services.AddSingleton<Casazen.Infrastructure.Data.AppDbContext>(world.Db);
        var portal = new OwnerPortalMonthlyStatementService(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
        var access = new OwnerPortalAccess(
            Guid.NewGuid(), [new OwnerPortalGrant(world.OrgId, owner, property, new DateTime(2026, 1, 1), null, OwnerPortalPermission.AccountingRead, null)]);

        var page = await portal.GetAsync(access, 2026, 10);

        var statement = Assert.Single(page.Statements);
        Assert.Equal(world.OrgId, statement.AgencyId);
        Assert.Equal(owner, statement.Statement.OwnerId);
        await Assert.ThrowsAsync<DomainForbiddenException>(() => portal.GetAsync(
            new OwnerPortalAccess(Guid.NewGuid(), [new OwnerPortalGrant(world.OrgId, owner, property, new DateTime(2026, 1, 1), null, OwnerPortalPermission.CalendarRead, null)]),
            2026, 10));
    }

    [Fact]
    public async Task PortalGetAsync_PartialGrant_NoAmountOfTheHiddenPropertyOrOfTheOwnerLevelIsShown()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, lake) = await OwnerWithAStayAsync(world);
        var hill = await world.PropertyAsync("CHF", (owner, 100m));
        var hidden = await world.StayAsync(hill, BookingSource.Direct, 377.77m, Day(10, 20), Day(10, 22));
        await world.Service.PostCorrectionAsync(world.OrgId, new OwnerCorrectionCommand
        {
            OwnerId = owner,
            Amount = -25m,
            Currency = "CHF",
            Date = new DateOnly(2026, 10, 28),
            Description = "Nota interna TEST",
        }, "auth0|agency");
        var version = await VersionRowAsync(world, owner, 10, "CHF");
        await PayoutAsync(world, owner, version, new DateOnly(2026, 11, 2), "CHF", 433.33m, 11m);
        var hiddenRef = BookingCodes.Format(world.Db.Bookings.Single(b => b.Id == hidden).BookingCode);
        var full = await world.Service.GetStatementAsync(world.OrgId, owner, 2026, 10, OwnerStatementAudience.Agency);
        Assert.NotEmpty(full.OwnerLines);
        Assert.NotEmpty(full.Transfers);

        var page = await PortalOver(world).GetAsync(Grant(world, owner, OwnerPortalPermission.AccountingRead, lake), 2026, 10);

        var statement = Assert.Single(page.Statements).Statement;
        Assert.Equal(lake, Assert.Single(statement.Properties).PropertyId);
        Assert.Empty(statement.OwnerLines);
        Assert.Empty(statement.Transfers);
        Assert.Empty(statement.Saldo);
        var totals = Assert.Single(statement.Totals);
        Assert.Equal(500m, totals.Stay);
        Assert.Equal((0m, 0m), (totals.Adjustments, totals.Withholding));
        Assert.Equal(statement.Properties.Single().Totals.Single().OwnerNet, totals.OwnerNet);
        Assert.Equal((3, 31), (statement.Nights.Booked, statement.Nights.Available));
        var json = System.Text.Json.JsonSerializer.Serialize(statement);
        Assert.DoesNotContain(hill.ToString(), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(hiddenRef, json, StringComparison.Ordinal);
        Assert.DoesNotContain("377.77", json, StringComparison.Ordinal);
        Assert.DoesNotContain("433.33", json, StringComparison.Ordinal);
        Assert.DoesNotContain("422.33", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Nota interna", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PortalGetAsync_EveryPropertyGranted_KeepsTheOwnerLinesAndTheSaldo()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, lake) = await OwnerWithAStayAsync(world);
        await PayoutAsync(world, owner, await VersionRowAsync(world, owner, 10, "CHF"), new DateOnly(2026, 11, 2), "CHF", 100m, 0m);

        var page = await PortalOver(world).GetAsync(Grant(world, owner, OwnerPortalPermission.AccountingRead, lake), 2026, 10);

        var statement = Assert.Single(page.Statements).Statement;
        Assert.Single(statement.Transfers);
        Assert.Equal(new OwnerMonthlyAmount("CHF", 100m), Assert.Single(statement.Saldo));
    }

    [Theory]
    [InlineData(OwnerPortalPermission.AccountingRead, false)]
    [InlineData(OwnerPortalPermission.AccountingRead | OwnerPortalPermission.CalendarRead, true)]
    [InlineData(OwnerPortalPermission.AccountingRead | OwnerPortalPermission.StaysRequest, true)]
    public async Task PortalGetAsync_OwnStays_OnlyWithTheCalendarOrStaysPermission(OwnerPortalPermission permissions, bool shown)
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, lake) = await OwnerWithAStayAsync(world);
        world.Db.OwnerStayRequests.Add(new OwnerStayRequest
        {
            OrgId = world.OrgId,
            PropertyId = lake,
            PropertyOwnerId = owner,
            RequestedByOwnerUserId = Guid.NewGuid(),
            StartDate = new DateOnly(2026, 10, 20),
            EndDate = new DateOnly(2026, 10, 24),
            Nights = 4,
            Status = OwnerStayStatus.Approved,
            CreatedAt = Day(10, 1),
            UpdatedAt = Day(10, 1),
        });
        await world.Db.SaveChangesAsync();

        var statement = Assert.Single((await PortalOver(world).GetAsync(Grant(world, owner, permissions, lake), 2026, 10)).Statements).Statement;

        Assert.Equal(shown ? 1 : 0, statement.OwnStays.Count);
        Assert.Equal(shown ? 4 : 0, statement.Nights.OwnStays);
        Assert.Equal(shown ? 4 : 0, statement.Properties.Single().Nights.OwnStays);
    }

    private static OwnerPortalAccess Grant(OwnerMonthEndWorld world, Guid owner, OwnerPortalPermission permissions, params Guid[] properties) =>
        new(Guid.NewGuid(), properties.Select(p => new OwnerPortalGrant(world.OrgId, owner, p, new DateTime(2026, 1, 1), null, permissions, null)).ToList());

    private static OwnerPortalMonthlyStatementService PortalOver(OwnerMonthEndWorld world)
    {
        var services = new ServiceCollection();
        services.AddScoped<IBackgroundTenantScope, NoTenantScope>();
        services.AddSingleton<IOwnerMonthlyStatementService>(world.Service);
        services.AddSingleton<Casazen.Infrastructure.Data.AppDbContext>(world.Db);
        return new OwnerPortalMonthlyStatementService(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
    }

    private static async Task<(Guid Owner, Guid Property)> OwnerWithAStayAsync(OwnerMonthEndWorld world)
    {
        var owner = await world.OwnerAsync();
        var property = await world.PropertyAsync("CHF", (owner, 100m));
        await world.MandateAsync(owner, 20m);
        await world.StayAsync(property, BookingSource.BookingCom, 500m, Day(10, 10), Day(10, 13), touristTax: 6m, otaCommission: 75m);
        return (owner, property);
    }

    private static async Task<Guid> VersionRowAsync(OwnerMonthEndWorld world, Guid owner, int month, string currency)
    {
        var version = new OwnerStatementVersion
        {
            OrgId = world.OrgId,
            PropertyOwnerId = owner,
            PeriodYear = 2026,
            PeriodMonth = month,
            VersionNumber = 1,
            Status = OwnerStatementVersionStatus.Approved,
            Currency = currency,
            EntriesSha256 = new string('0', OwnerStatementVersion.HashLength),
            CreatedAt = Day(month, 28),
        };
        world.Db.OwnerStatementVersions.Add(version);
        await world.Db.SaveChangesAsync();
        return version.Id;
    }

    private static async Task<Guid> PayoutAsync(
        OwnerMonthEndWorld world, Guid owner, Guid version, DateOnly paidOn, string currency, decimal gross, decimal withholding,
        OwnerPayoutStatus status = OwnerPayoutStatus.Confirmed)
    {
        var payout = new OwnerPayout
        {
            OrgId = world.OrgId,
            PropertyOwnerId = owner,
            OwnerStatementVersionId = version,
            IdempotencyKey = Guid.NewGuid().ToString("N"),
            PaidOn = paidOn,
            Currency = currency,
            GrossAmount = gross,
            WithholdingAmount = withholding,
            NetAmount = gross - withholding,
            Status = status,
            ConfirmedAt = paidOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
        };
        world.Db.OwnerPayouts.Add(payout);
        await world.Db.SaveChangesAsync();
        return payout.Id;
    }

    private static async Task BatchAsync(OwnerMonthEndWorld world, Guid owner, Guid payout, WireBatchStatus status, DateOnly execution)
    {
        var batch = new WireBatch { OrgId = world.OrgId, Currency = "CHF", DebitAccount = "CH0000000000000000000", Status = status, ExecutionDate = execution };
        world.Db.WireBatches.Add(batch);
        world.Db.WireBatchPayouts.Add(new WireBatchPayout
        {
            OrgId = world.OrgId,
            WireBatchId = batch.Id,
            OwnerPayoutId = payout,
            PropertyOwnerId = owner,
            EndToEndId = WireBatchPayout.EndToEndIdOf(payout),
        });
        await world.Db.SaveChangesAsync();
    }

    private sealed class NoTenantScope : IBackgroundTenantScope
    {
        public void EnterOrg(Guid orgId)
        {
        }
    }
}
