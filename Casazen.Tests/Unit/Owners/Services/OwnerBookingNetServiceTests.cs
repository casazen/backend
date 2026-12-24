using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Owners.Services;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using static Casazen.Tests.Unit.Services.OwnerMonthEndWorld;

namespace Casazen.Tests.Unit.Owners.Services;

public class OwnerBookingNetServiceTests
{
    [Fact]
    public async Task GetAsync_OpenMonth_IsAnEstimateFromThePlanner()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, _, stay) = await OwnerWithAStayAsync(world);

        var net = await world.Service.GetAsync(world.OrgId, stay);

        Assert.NotNull(net);
        Assert.True(net.HasOwners);
        Assert.Equal(OwnerNetStatus.Estimate, net.Status);
        Assert.Equal((2026, 10), (net.Year, net.Month));
        var share = Assert.Single(net.Owners);
        Assert.Equal(owner, share.OwnerId);
        Assert.Equal(500m, Line(share, OwnerNetLineKind.Stay));
        Assert.Equal(-75m, Line(share, OwnerNetLineKind.ChannelCommission));
        Assert.Equal(425m, Line(share, OwnerNetLineKind.Base));
        Assert.True(Line(share, OwnerNetLineKind.AgencyCommission) < 0m);
        Assert.Equal(425m + Line(share, OwnerNetLineKind.AgencyCommission) + Line(share, OwnerNetLineKind.Costs), share.Net);
        Assert.Equal(share.Net, net.Net);
        Assert.NotNull(share.AgencyRule);
        Assert.True(share.AgencyRule.Percent > 0m);
    }

    [Fact]
    public async Task GetAsync_PublishedMonth_ReadsThePostedLines()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, _, stay) = await OwnerWithAStayAsync(world);
        var estimate = (await world.Service.GetAsync(world.OrgId, stay))!;
        foreach (var action in new[] { OwnerBulkAction.Post, OwnerBulkAction.Generate, OwnerBulkAction.Approve, OwnerBulkAction.Publish })
            Assert.All(await world.BulkAsync(action, owner), r => Assert.True(r.Ok, $"{action}: {r.Code}"));

        var final = (await world.Service.GetAsync(world.OrgId, stay))!;

        Assert.Equal(OwnerNetStatus.Final, final.Status);
        Assert.Equal(estimate.Owners.Single().Lines, final.Owners.Single().Lines);
    }

    [Fact]
    public async Task GetAsync_PropertyWithoutOwners_HasNoOwners()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var property = await world.PropertyAsync("EUR");
        var stay = await world.StayAsync(property, BookingSource.Direct, 300m, Day(10, 1), Day(10, 3));

        var net = await world.Service.GetAsync(world.OrgId, stay);

        Assert.NotNull(net);
        Assert.False(net.HasOwners);
        Assert.Empty(net.Owners);
    }

    [Fact]
    public async Task GetAsync_BookingOfAnotherOrg_IsNotFound()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var other = await OwnerMonthEndWorld.CreateAsync(sameDatabaseAs: world);
        var (_, _, stay) = await OwnerWithAStayAsync(world);

        Assert.Null(await other.Service.GetAsync(other.OrgId, stay));
    }

    [Fact]
    public async Task Portal_ListsOnlyTheCallersShare_WithoutGuestData()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property, stay) = await OwnerWithAStayAsync(world);
        var (stranger, strangerProperty, _) = await OwnerWithAStayAsync(world);
        var portal = PortalOver(world);
        var access = Access(world, owner, property, OwnerPortalPermission.AccountingRead);

        var page = await portal.ListAsync(access, new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), OwnerPortalCountBy.Departure, null);

        var group = Assert.Single(page.Currencies);
        var row = Assert.Single(group.Rows);
        var code = world.Db.Bookings.Single(b => b.Id == stay).BookingCode;
        Assert.Equal(BookingCodes.Format(code), row.BookingRef);
        Assert.Equal(property, row.PropertyId);
        Assert.Equal(3, row.Nights);
        Assert.Equal(OwnerPortalChannel.BookingCom, row.Channel);
        Assert.Equal(row.Net, group.Totals.Net);
        Assert.DoesNotContain(typeof(OwnerPortalBookingRow).GetProperties(), p => p.Name.Contains("Guest", StringComparison.Ordinal));

        var share = await portal.GetNetAsync(access, row.BookingRef);
        Assert.Equal(owner, share.OwnerId);
        Assert.Equal(row.Net, share.Net);

        var strangerCode = BookingCodes.Format(world.Db.Bookings.Single(b => b.PropertyId == strangerProperty).BookingCode);
        await Assert.ThrowsAsync<NotFoundException>(() => portal.GetNetAsync(access, strangerCode));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            portal.ListAsync(access, null, null, OwnerPortalCountBy.Departure, strangerProperty));
        Assert.NotEqual(owner, stranger);
    }

    [Fact]
    public async Task Portal_WithOwnStays_ListsTheCallersApprovedStaysWithoutAmounts()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property, _) = await OwnerWithAStayAsync(world);
        var (stranger, strangerProperty, _) = await OwnerWithAStayAsync(world);
        var mine = await OwnStayAsync(world, owner, property, new DateOnly(2026, 10, 20), new DateOnly(2026, 10, 23), OwnerStayStatus.Approved);
        await OwnStayAsync(world, owner, property, new DateOnly(2026, 10, 25), new DateOnly(2026, 10, 27), OwnerStayStatus.Requested);
        await OwnStayAsync(world, stranger, strangerProperty, new DateOnly(2026, 10, 20), new DateOnly(2026, 10, 23), OwnerStayStatus.Approved);
        var access = Access(world, owner, property, OwnerPortalPermission.AccountingRead | OwnerPortalPermission.CalendarRead);
        var (from, to) = (new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31));

        var page = await PortalOver(world).ListAsync(access, from, to, OwnerPortalCountBy.Departure, null, withOwnStays: true);
        var without = await PortalOver(world).ListAsync(access, from, to, OwnerPortalCountBy.Departure, null);
        var accountingOnly = await PortalOver(world).ListAsync(
            Access(world, owner, property, OwnerPortalPermission.AccountingRead), from, to, OwnerPortalCountBy.Departure, null, withOwnStays: true);

        var stay = Assert.Single(page.OwnStays);
        Assert.Equal(mine, stay.StayId);
        Assert.Equal(property, stay.PropertyId);
        Assert.Equal((3, 3), (stay.Nights, stay.NightsInPeriod));
        Assert.DoesNotContain(typeof(OwnerPortalOwnStay).GetProperties(), p => p.PropertyType == typeof(decimal) || p.Name.Contains("Guest", StringComparison.Ordinal));
        Assert.Empty(without.OwnStays);
        Assert.Empty(accountingOnly.OwnStays);
    }

    [Fact]
    public async Task Portal_Withholding_FollowsTheOwnersRegime_AndOnlyForItsStays()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property, stay) = await OwnerWithAStayAsync(world);
        var (_, strangerProperty, _) = await OwnerWithAStayAsync(world);
        var access = Access(world, owner, property, OwnerPortalPermission.AccountingRead);
        var code = BookingCodes.Format(world.Db.Bookings.Single(b => b.Id == stay).BookingCode);
        var strangerCode = BookingCodes.Format(world.Db.Bookings.Single(b => b.PropertyId == strangerProperty).BookingCode);

        var withholding = await PortalOver(world).GetWithholdingAsync(access, code);

        Assert.Equal(new OwnerNetWithholding(false, null, false), withholding);
        await Assert.ThrowsAsync<NotFoundException>(() => PortalOver(world).GetWithholdingAsync(access, strangerCode));
    }

    [Fact]
    public async Task Portal_WithoutAccountingRead_IsForbidden()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property, _) = await OwnerWithAStayAsync(world);
        var access = Access(world, owner, property, OwnerPortalPermission.CalendarRead);

        await Assert.ThrowsAsync<DomainForbiddenException>(() =>
            PortalOver(world).ListAsync(access, null, null, OwnerPortalCountBy.Departure, null));
    }

    [Theory]
    [InlineData("2026-10-31", "2026-10-01")]
    [InlineData("2026-01-01", "2027-01-02")]
    public async Task Portal_InvalidPeriod_IsRefused(string from, string to)
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property, _) = await OwnerWithAStayAsync(world);
        var access = Access(world, owner, property, OwnerPortalPermission.AccountingRead);

        var error = await Assert.ThrowsAsync<DomainRuleException>(() =>
            PortalOver(world).ListAsync(access, DateOnly.Parse(from), DateOnly.Parse(to), OwnerPortalCountBy.Departure, null));
        Assert.Equal(OwnerPortalBookingErrors.PeriodInvalid, error.Code);
    }

    [Fact]
    public async Task GetAsync_AHandCostOfTheStay_IsListedWaiting_ThenCountedOnceApproved()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (_, property, stay) = await OwnerWithAStayAsync(world);
        var service = WithOwnerBookingNet(world);
        var before = Line((await service.GetAsync(world.OrgId, stay))!.Owners.Single(), OwnerNetLineKind.Costs);

        var cost = await service.CreateChargeAsync(world.OrgId, HandCost(property, stay), OwnerMonthEndWorld.UserId);

        Assert.Equal(stay, cost.BookingId);
        Assert.Equal(DateOnly.FromDateTime(world.Db.Bookings.Single(b => b.Id == stay).CheckOutDate), cost.EffectiveFrom);
        var waiting = Assert.Single((await service.GetAsync(world.OrgId, stay))!.Owners.Single().Adjustments!);
        Assert.False(waiting.Counted);
        Assert.Equal(-40m, waiting.Amount);
        Assert.Equal("Riparazione persiana TEST", waiting.Description);

        await service.ApproveChargeAsync(world.OrgId, cost.Id, OwnerMonthEndWorld.UserId);

        var share = (await service.GetAsync(world.OrgId, stay))!.Owners.Single();
        var counted = Assert.Single(share.Adjustments!);
        Assert.True(counted.Counted);
        Assert.Equal(OwnerChargeStatus.Approved, counted.Status);
        Assert.True(Line(share, OwnerNetLineKind.Costs) < before);
    }

    [Fact]
    public async Task GetAsync_CostsOfTheMandate_AreNamedOneByOne()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, _, stay) = await OwnerWithAStayAsync(world);
        var mandate = world.Db.OwnerMandates.Single(m => m.PropertyOwnerId == owner);
        mandate.CleaningFlatRate = 45m;
        mandate.LinenFlatRate = 12m;
        await world.Db.SaveChangesAsync();

        var share = (await world.Service.GetAsync(world.OrgId, stay))!.Owners.Single();

        Assert.Equal([(OwnerNetCostKind.Cleaning, -45m), (OwnerNetCostKind.Linen, -12m)], share.Costs.Select(c => (c.Kind, c.Amount)));
        Assert.Equal(Line(share, OwnerNetLineKind.Costs), share.Costs.Sum(c => c.Amount));
    }

    [Fact]
    public async Task CreateChargeAsync_ACostOfAStay_NeedsTheFlagAndTheStaysOwnProperty()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (_, property, stay) = await OwnerWithAStayAsync(world);
        var otherProperty = await world.PropertyAsync("CHF");

        var flagOff = await Assert.ThrowsAsync<DomainRuleException>(() =>
            world.Service.CreateChargeAsync(world.OrgId, HandCost(property, stay), OwnerMonthEndWorld.UserId));
        var wrongProperty = await Assert.ThrowsAsync<DomainRuleException>(() =>
            WithOwnerBookingNet(world).CreateChargeAsync(world.OrgId, HandCost(otherProperty, stay), OwnerMonthEndWorld.UserId));
        var otherOrg = await OwnerMonthEndWorld.CreateAsync(sameDatabaseAs: world);

        Assert.Equal(OwnerAccountingErrors.ChargeInvalid, flagOff.Code);
        Assert.Equal(OwnerAccountingErrors.ChargeInvalid, wrongProperty.Code);
        await Assert.ThrowsAnyAsync<Exception>(() =>
            WithOwnerBookingNet(otherOrg).CreateChargeAsync(otherOrg.OrgId, HandCost(property, stay), OwnerMonthEndWorld.UserId));
        Assert.DoesNotContain(world.Db.OwnerCharges, c => c.BookingId == stay);
    }

    private static OwnerChargeCommand HandCost(Guid property, Guid stay) => new()
    {
        PropertyId = property,
        Kind = OwnerChargeKind.Expense,
        Recurrence = OwnerChargeRecurrence.OneTime,
        Description = "Riparazione persiana TEST",
        Amount = 40m,
        Currency = "CHF",
        BookingId = stay,
    };

    private static OwnerAccountingService WithOwnerBookingNet(OwnerMonthEndWorld world)
    {
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.OwnerBookingNet)).Returns(true);
        return new OwnerAccountingService(
            world.Db, world.Fiscal, world.Clock, NullLogger<OwnerAccountingService>.Instance,
            featureFlags: flags.Object);
    }

    private static decimal Line(OwnerNetShare share, OwnerNetLineKind kind) => share.Lines.Single(l => l.Kind == kind).Amount;

    private static async Task<(Guid Owner, Guid Property, Guid Stay)> OwnerWithAStayAsync(OwnerMonthEndWorld world)
    {
        var owner = await world.OwnerAsync();
        var property = await world.PropertyAsync("CHF", (owner, 100m));
        await world.MandateAsync(owner, 20m);
        var stay = await world.StayAsync(property, BookingSource.BookingCom, 500m, Day(10, 10), Day(10, 13), touristTax: 6m, otaCommission: 75m);
        return (owner, property, stay);
    }

    private static async Task<Guid> OwnStayAsync(OwnerMonthEndWorld world, Guid owner, Guid property, DateOnly start, DateOnly end, OwnerStayStatus status)
    {
        var stay = new OwnerStayRequest
        {
            OrgId = world.OrgId,
            PropertyId = property,
            PropertyOwnerId = owner,
            RequestedByOwnerUserId = Guid.NewGuid(),
            StartDate = start,
            EndDate = end,
            Nights = end.DayNumber - start.DayNumber,
            Status = status,
            CreatedAt = Day(10, 1),
            UpdatedAt = Day(10, 1),
        };
        world.Db.OwnerStayRequests.Add(stay);
        await world.Db.SaveChangesAsync();
        return stay.Id;
    }

    private static OwnerPortalAccess Access(OwnerMonthEndWorld world, Guid owner, Guid property, OwnerPortalPermission permissions) =>
        new(Guid.NewGuid(), [new OwnerPortalGrant(world.OrgId, owner, property, new DateTime(2026, 1, 1), null, permissions, null)]);

    private static OwnerPortalBookingService PortalOver(OwnerMonthEndWorld world)
    {
        var services = new ServiceCollection();
        services.AddScoped<IBackgroundTenantScope, RecordingTenantScope>();
        services.AddSingleton<IOwnerBookingNetService>(world.Service);
        services.AddSingleton<Casazen.Infrastructure.Data.AppDbContext>(world.Db);
        return new OwnerPortalBookingService(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), world.Clock);
    }

    private sealed class RecordingTenantScope : IBackgroundTenantScope
    {
        public void EnterOrg(Guid orgId)
        {
        }
    }
}
