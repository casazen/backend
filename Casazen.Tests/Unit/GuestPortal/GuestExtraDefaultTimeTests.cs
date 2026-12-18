using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.GuestPortal;

public sealed class GuestExtraDefaultTimeTests
{
    [Theory]
    [InlineData(GuestHostExtraCalendar.LateCheckOut, "13:00", null, null, "13:00")]
    [InlineData(GuestHostExtraCalendar.LateCheckOut, "13:00", null, "10:00", "13:00")]
    [InlineData(GuestHostExtraCalendar.LateCheckOut, "13:00", null, "13:00", null)]
    [InlineData(GuestHostExtraCalendar.LateCheckOut, "13:00", null, "14:00", null)]
    [InlineData(GuestHostExtraCalendar.EarlyCheckIn, "12:00", "15:00", null, "12:00")]
    [InlineData(GuestHostExtraCalendar.EarlyCheckIn, "16:00", "15:00", null, null)]
    [InlineData(GuestHostExtraCalendar.None, "13:00", null, null, null)]
    [InlineData(GuestHostExtraCalendar.LateCheckOut, null, null, null, null)]
    public void For_KeepsTheDefaultOnlyWhenItMovesTheStandardTimeOfTheHome(
        GuestHostExtraCalendar calendar, string? defaultTime, string? checkInFrom, string? checkOutBy, string? expected)
    {
        var extra = new GuestHostExtra { Calendar = calendar, DefaultTime = Time(defaultTime) };

        Assert.Equal(Time(expected), GuestExtraDefaultTime.For(extra, Time(checkInFrom), Time(checkOutBy)));
    }

    [Theory]
    [InlineData(GuestHostExtraCalendar.None, null, true)]
    [InlineData(GuestHostExtraCalendar.None, "13:00", false)]
    [InlineData(GuestHostExtraCalendar.LateCheckOut, "13:00", true)]
    [InlineData(GuestHostExtraCalendar.EarlyCheckIn, null, true)]
    public void IsValid_RejectsADefaultTimeOnAnExtraThatMovesNoTime(GuestHostExtraCalendar calendar, string? defaultTime, bool expected) =>
        Assert.Equal(expected, GuestExtraDefaultTime.IsValid(calendar, Time(defaultTime)));

    [Fact]
    public async Task OrderAsync_LateCheckOutWithDefault_MovesTheDepartureOncePaidWithoutAskingTheHost()
    {
        using var world = new GuestPortalTestWorld();
        var portal = await OpenAsync(world);
        var flags = new TestFeatureFlags(FeatureFlags.GuestPortal, FeatureFlags.BookingFlowAgreedTimes);
        var service = Service(world, flags);
        var extra = await SaveAsync(service, portal, GuestHostExtraCalendar.LateCheckOut, new TimeOnly(15, 30), requiresApproval: false);

        var view = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);
        var unpaid = (await world.OverviewService(flags: flags).GetAsync(portal))!.Stay;
        var order = await world.Db.GuestHostExtraOrders.SingleAsync();
        order.Status = GuestHostExtraStatus.Paid;
        await world.Db.SaveChangesAsync();
        world.Db.ChangeTracker.Clear();
        var paid = (await world.OverviewService(flags: flags).GetAsync(portal))!.Stay;

        Assert.Equal("15:30", view.AgreedTime);
        Assert.Null(unpaid.AgreedCheckOutTime);
        Assert.Equal("15:30", paid.AgreedCheckOutTime);
    }

    [Fact]
    public async Task OrderAsync_FlagOff_LeavesTheTimeToTheHost()
    {
        using var world = new GuestPortalTestWorld();
        var portal = await OpenAsync(world);
        var service = Service(world, new TestFeatureFlags(FeatureFlags.GuestPortal));
        var extra = await SaveAsync(service, portal, GuestHostExtraCalendar.LateCheckOut, new TimeOnly(15, 30), requiresApproval: false);

        await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);

        Assert.Null((await world.Db.GuestHostExtraOrders.SingleAsync()).AgreedTime);
    }

    [Fact]
    public async Task ChangeStatusAsync_ApprovedWithoutATime_KeepsTheDefaultOfTheExtra()
    {
        using var world = new GuestPortalTestWorld();
        var portal = await OpenAsync(world);
        var service = Service(world, new TestFeatureFlags(
            FeatureFlags.GuestPortal, FeatureFlags.BookingFlowAgreedTimes, FeatureFlags.GuestExtrasPayAfterApproval));
        var extra = await SaveAsync(service, portal, GuestHostExtraCalendar.LateCheckOut, new TimeOnly(15, 30), requiresApproval: true);
        var order = await service.OrderAsync(portal, extra, 1, Guid.NewGuid(), default);

        Assert.True(await service.ChangeStatusAsync(portal.OrgId, portal.BookingId, order.Id, GuestHostExtraStatus.CapturePending, true, default));

        var saved = await world.Db.GuestHostExtraOrders.AsNoTracking().SingleAsync();
        Assert.Equal(GuestHostExtraStatus.ReadyToPay, saved.Status);
        Assert.Equal(new TimeOnly(15, 30), saved.AgreedTime);
    }

    [Fact]
    public async Task SaveAsync_ExtraThatMovesNoTime_DropsTheDefault()
    {
        using var world = new GuestPortalTestWorld();
        var portal = await OpenAsync(world);
        var service = Service(world, new TestFeatureFlags(FeatureFlags.GuestPortal, FeatureFlags.BookingFlowAgreedTimes));

        var extra = await SaveAsync(service, portal, GuestHostExtraCalendar.None, new TimeOnly(15, 30), requiresApproval: false);

        Assert.Null((await world.Db.GuestHostExtras.AsNoTracking().SingleAsync(x => x.Id == extra)).DefaultTime);
    }

    private static TimeOnly? Time(string? value) => value is null ? null : TimeOnly.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<Guid> SaveAsync(GuestHostExtraService service, PortalContext portal, GuestHostExtraCalendar calendar,
        TimeOnly defaultTime, bool requiresApproval)
    {
        var (extra, _) = await service.SaveAsync(portal.OrgId, portal.PropertyId, Guid.Empty, new GuestHostExtra
        {
            Name = "Late check-out",
            Price = 20m,
            Calendar = calendar,
            DefaultTime = defaultTime,
            RequiresApproval = requiresApproval,
        }, true, _ => Task.FromResult(true), default);
        return extra!.Value;
    }

    private static async Task<PortalContext> OpenAsync(GuestPortalTestWorld world)
    {
        world.Org.ConnectChargesEnabled = true;
        world.Org.StripeConnectedAccountId = "acct_extra";
        world.Db.Orgs.Update(world.Org);
        await world.Db.SaveChangesAsync();
        world.Db.ChangeTracker.Clear();
        return await world.ContextAsync();
    }

    private static GuestHostExtraService Service(GuestPortalTestWorld world, IFeatureFlags flags) =>
        new(world.Db, new Mock<IStripeService>(MockBehavior.Strict).Object,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Stripe:PublishableKey"] = "pk_test_mock" }).Build(),
            [], world.Clock, world.Logs.CreateLogger<GuestHostExtraService>(), flags);
}
