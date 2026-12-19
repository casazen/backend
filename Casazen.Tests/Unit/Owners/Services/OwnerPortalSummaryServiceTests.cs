using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Multitenancy;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Owners.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using static Casazen.Tests.Unit.Services.OwnerMonthEndWorld;

namespace Casazen.Tests.Unit.Owners.Services;

public class OwnerPortalSummaryServiceTests
{
    [Fact]
    public async Task GetAsync_Month_SumsTheNetOfTheStaysAndKeepsTheOwnStaysApart()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property, _) = await OwnerWithAStayAsync(world);
        await OwnStayAsync(world, owner, property, new DateOnly(2026, 10, 20), new DateOnly(2026, 10, 23));
        var access = Access(world, owner, property, OwnerPortalPermission.AccountingRead | OwnerPortalPermission.CalendarRead);
        var row = Assert.Single((await world.Service.ListForOwnerAsync(
            world.OrgId, owner, [property], new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), OwnerPortalCountBy.Departure)));

        var summary = await SummaryOver(world).GetAsync(access, 2026, 10);

        Assert.Equal((2026, 10), (summary.Year, summary.Month));
        Assert.Equal(new OwnerPortalNights(3, 3, 31, Math.Round(3m / 31, 4), 3, 3), summary.Nights);
        var house = Assert.Single(summary.Properties);
        Assert.Equal(property, house.PropertyId);
        Assert.Equal(world.OrgId, house.AgencyId);
        Assert.Equal("CHF", house.Currency);
        Assert.Equal((3, 3), (house.MonthBooked, house.MonthOwnStays));
        Assert.Equal(row.Net, house.MonthNet);
        Assert.False(house.IsFinal);
        var chf = Assert.Single(summary.Currencies);
        Assert.Equal("CHF", chf.Currency);
        Assert.Equal(row.Net, chf.YearNet);
        Assert.Equal(row.Net, chf.YearNetEstimate);
        Assert.Null(chf.LastStatement);
        Assert.Equal(new OwnerPortalNextPayout(2026, 10, row.Net), chf.NextPayoutEstimate);
    }

    [Fact]
    public async Task GetAsync_PublishedMonth_IsFinalAndNoLongerTheNextPayout()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property, _) = await OwnerWithAStayAsync(world);
        foreach (var action in new[] { OwnerBulkAction.Post, OwnerBulkAction.Generate, OwnerBulkAction.Approve, OwnerBulkAction.Publish })
            Assert.All(await world.BulkAsync(action, owner), r => Assert.True(r.Ok, $"{action}: {r.Code}"));

        var summary = await SummaryOver(world).GetAsync(Access(world, owner, property, OwnerPortalPermission.AccountingRead), 2026, 10);

        Assert.True(Assert.Single(summary.Properties).IsFinal);
        var chf = Assert.Single(summary.Currencies);
        Assert.Equal(0m, chf.YearNetEstimate);
        Assert.Null(chf.NextPayoutEstimate);
    }

    [Fact]
    public async Task GetAsync_LastStatement_IsTheNetBeforeTheWithholdingAndTheTransferApart()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property, _) = await OwnerWithAStayAsync(world);
        var access = Access(world, owner, property, OwnerPortalPermission.AccountingRead);
        var september = Statement(access.OwnerUserId, 9, period: 400m, withholding: -84m) with
        {
            PayoutSlips = [new OwnerPortalPayoutSlip(Guid.NewGuid(), 1, new DateOnly(2026, 10, 5), "CHF", 316m)],
        };
        var replaced = Statement(access.OwnerUserId, 10, period: 999m, withholding: 0m) with { Superseded = true };
        var portal = new Mock<IOwnerPortalService>();
        portal.Setup(p => p.GetOwnerStatementsAsync(access.OwnerUserId, It.IsAny<CancellationToken>())).ReturnsAsync([replaced, september]);

        var last = Assert.Single((await SummaryOver(world, portal.Object).GetAsync(access, 2026, 10)).Currencies).LastStatement;

        Assert.NotNull(last);
        Assert.Equal(september.StatementId, last.StatementId);
        Assert.Equal((2026, 9), (last.Year, last.Month));
        Assert.Equal(484m, last.Net);
        Assert.True(last.Paid);
        Assert.Equal(new DateOnly(2026, 10, 5), last.PaidOn);
        Assert.Equal(316m, last.PaidAmount);
    }

    [Fact]
    public async Task GetAsync_Payload_CarriesNoGuestData()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property, stay) = await OwnerWithAStayAsync(world);
        await OwnStayAsync(world, owner, property, new DateOnly(2026, 10, 20), new DateOnly(2026, 10, 23));
        var guest = world.Db.Guests.Single(g => g.Id == world.Db.Bookings.Single(b => b.Id == stay).GuestId);

        var summary = await SummaryOver(world).GetAsync(
            Access(world, owner, property, OwnerPortalPermission.AccountingRead | OwnerPortalPermission.CalendarRead), 2026, 10);
        var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.DoesNotContain(guest.LastName, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(guest.Email!, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@", json, StringComparison.Ordinal);
        Assert.DoesNotContain("guest", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("phone", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("document", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetAsync_AnotherOwnerOfTheSameAgency_IsNotCounted()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property, _) = await OwnerWithAStayAsync(world);
        var (stranger, strangerProperty, _) = await OwnerWithAStayAsync(world);
        await OwnStayAsync(world, stranger, strangerProperty, new DateOnly(2026, 10, 20), new DateOnly(2026, 10, 23));

        var summary = await SummaryOver(world).GetAsync(
            Access(world, owner, property, OwnerPortalPermission.AccountingRead | OwnerPortalPermission.CalendarRead), 2026, 10);

        Assert.Equal([property], summary.Properties.Select(p => p.PropertyId));
        Assert.Equal((3, 0), (summary.Nights.MonthBooked, summary.Nights.MonthOwnStays));
    }

    [Fact]
    public async Task GetAsync_AGrantNamingAPropertyOfAnotherAgency_ReadsNothingOfIt()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var other = await OwnerMonthEndWorld.CreateAsync(sameDatabaseAs: world);
        var (owner, _, _) = await OwnerWithAStayAsync(world);
        var (_, foreignProperty, _) = await OwnerWithAStayAsync(other);

        var summary = await SummaryOver(world).GetAsync(Access(world, owner, foreignProperty, OwnerPortalPermission.AccountingRead), 2026, 10);

        Assert.Empty(summary.Properties);
        Assert.Empty(summary.Currencies);
        Assert.Equal(0, summary.Nights.MonthBooked);
    }

    [Fact]
    public async Task GetAsync_WithoutAccountingRead_IsForbidden()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property, _) = await OwnerWithAStayAsync(world);

        await Assert.ThrowsAsync<DomainForbiddenException>(() =>
            SummaryOver(world).GetAsync(Access(world, owner, property, OwnerPortalPermission.CalendarRead), 2026, 10));
    }

    [Theory]
    [InlineData(2026, 13)]
    [InlineData(2026, 0)]
    [InlineData(1999, 5)]
    [InlineData(null, 5)]
    [InlineData(2026, null)]
    public async Task GetAsync_InvalidMonth_IsRefused(int? year, int? month)
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property, _) = await OwnerWithAStayAsync(world);

        var error = await Assert.ThrowsAsync<DomainRuleException>(() =>
            SummaryOver(world).GetAsync(Access(world, owner, property, OwnerPortalPermission.AccountingRead), year, month));
        Assert.Equal(OwnerPortalSummaryErrors.MonthInvalid, error.Code);
    }

    [Fact]
    public async Task GetAsync_WithoutAMonth_IsTheCurrentOne()
    {
        var world = await OwnerMonthEndWorld.CreateAsync();
        var (owner, property, _) = await OwnerWithAStayAsync(world);

        var summary = await SummaryOver(world).GetAsync(Access(world, owner, property, OwnerPortalPermission.AccountingRead), null, null);

        Assert.Equal((2026, 11), (summary.Year, summary.Month));
        Assert.Equal(new OwnerPortalNextPayout(2026, 10, Assert.Single(summary.Currencies).YearNet), summary.Currencies[0].NextPayoutEstimate);
    }

    private static async Task<(Guid Owner, Guid Property, Guid Stay)> OwnerWithAStayAsync(OwnerMonthEndWorld world)
    {
        var owner = await world.OwnerAsync();
        var property = await world.PropertyAsync("CHF", (owner, 100m));
        await world.MandateAsync(owner, 20m);
        var stay = await world.StayAsync(property, BookingSource.BookingCom, 500m, Day(10, 10), Day(10, 13), otaCommission: 75m);
        return (owner, property, stay);
    }

    private static async Task OwnStayAsync(OwnerMonthEndWorld world, Guid owner, Guid property, DateOnly start, DateOnly end)
    {
        world.Db.OwnerStayRequests.Add(new OwnerStayRequest
        {
            OrgId = world.OrgId,
            PropertyId = property,
            PropertyOwnerId = owner,
            RequestedByOwnerUserId = Guid.NewGuid(),
            StartDate = start,
            EndDate = end,
            Nights = end.DayNumber - start.DayNumber,
            Status = OwnerStayStatus.Approved,
            CreatedAt = Day(10, 1),
            UpdatedAt = Day(10, 1),
        });
        await world.Db.SaveChangesAsync();
    }

    private static OwnerPortalStatementInfo Statement(Guid ownerUser, int month, decimal period, decimal withholding) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "TEST Agenzia", 2026, month, 1, "CHF", Day(month, 28), false, null, true,
            new OwnerStatementTotals(500m, -75m, withholding, -80m, 0m, 0m, period, 0m, 0m, period));

    private static OwnerPortalAccess Access(OwnerMonthEndWorld world, Guid owner, Guid property, OwnerPortalPermission permissions) =>
        new(Guid.NewGuid(), [new OwnerPortalGrant(world.OrgId, owner, property, new DateTime(2026, 1, 1), null, permissions, null)]);

    private static OwnerPortalSummaryService SummaryOver(OwnerMonthEndWorld world, IOwnerPortalService? portal = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<IBackgroundTenantScope, NoTenantScope>();
        services.AddSingleton<IOwnerBookingNetService>(world.Service);
        services.AddSingleton<AppDbContext>(world.Db);
        if (portal is null)
        {
            var none = new Mock<IOwnerPortalService>();
            none.Setup(p => p.GetOwnerStatementsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
            portal = none.Object;
        }

        return new OwnerPortalSummaryService(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), portal, world.Clock);
    }

    private sealed class NoTenantScope : IBackgroundTenantScope
    {
        public void EnterOrg(Guid orgId)
        {
        }
    }
}
