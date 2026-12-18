using Casazen.Core.Features;
using Casazen.Core.GuestPortal;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.GuestPortal;

public sealed class GuestPortalRedesignOverviewTests : IDisposable
{
    private readonly GuestPortalTestWorld _world = new();
    private readonly TestFeatureFlags _flags = new(FeatureFlags.GuestPortal, FeatureFlags.GuestPortalRedesign);

    public void Dispose() => _world.Dispose();

    [Fact]
    public async Task GetAsync_RedesignOn_ShowsOnlyHttpsPhotosOfTheHouse()
    {
        var property = await _world.Db.Properties.SingleAsync();
        property.PhotoUrls = ["http://cdn.example.com/a.jpg", " https://cdn.example.com/b.jpg ", "https://cdn.example.com/b.jpg", "not a url"];
        await _world.Db.SaveChangesAsync();

        var overview = await Overview().GetAsync(await _world.ContextAsync());

        Assert.Equal(["https://cdn.example.com/b.jpg"], overview!.Photos);
    }

    [Fact]
    public async Task GetAsync_RedesignOff_SendsNoPhotosAndNoNewSections()
    {
        var overview = await _world.OverviewService(sections: Sections(new TestFeatureFlags()), nextSteps: Steps(new TestFeatureFlags()))
            .GetAsync(await _world.ContextAsync());

        Assert.Null(overview!.Photos);
        Assert.Null(overview.Welcome);
        Assert.Equal([GuestPortalSectionKeys.Stay], overview.Sections.Select(s => s.Key));
        Assert.Equal(StayOverviewNextStep.WelcomeKey, overview.NextStep!.Key);
    }

    [Fact]
    public async Task GetAsync_RedesignOn_GreetsTheGuestByFirstNameWithTheHoursOfTheHouse()
    {
        var property = await _world.Db.Properties.SingleAsync();
        property.CheckInFrom = new TimeOnly(15, 0);
        property.CheckOutBy = new TimeOnly(10, 30);
        var guest = await _world.Db.Guests.IgnoreQueryFilters().SingleAsync();
        guest.FirstName = "  Sophie Marie ";
        await _world.Db.SaveChangesAsync();

        var overview = await Overview().GetAsync(await _world.ContextAsync());

        Assert.Equal(new GuestPortalWelcome("Sophie", "15:00", "10:30"), overview!.Welcome);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData("Anna", "Anna")]
    public void FirstName_KeepsOnlyTheFirstWord(string? value, string? expected) =>
        Assert.Equal(expected, GuestPortalOverviewService.FirstName(value));

    [Fact]
    public void Photos_NoHousePhoto_FallsBackToTheHostHero()
    {
        Assert.Equal(["https://cdn.example.com/hero.jpg"], GuestPortalOverviewService.Photos([], "https://cdn.example.com/hero.jpg"));
        Assert.Empty(GuestPortalOverviewService.Photos(null, "http://cdn.example.com/hero.jpg"));
        Assert.Equal(GuestPortalOverviewService.MaxPhotos,
            GuestPortalOverviewService.Photos(Enumerable.Range(0, 20).Select(i => $"https://cdn.example.com/{i}.jpg"), null).Count);
    }

    [Fact]
    public async Task GetAsync_CheckInToDo_IsTheNextStepWithABadge()
    {
        var overview = await Overview().GetAsync(await _world.ContextAsync());

        var checkIn = Assert.Single(overview!.Sections, s => s.Key == GuestPortalSectionKeys.CheckIn);
        Assert.Equal((GuestPortalSectionStates.Attention, 1), (checkIn.State, checkIn.Badge));
        Assert.Equal(CheckInNextStep.StartKey, overview.NextStep!.Key);
    }

    [Fact]
    public async Task GetAsync_ApprovedExtraToPay_ComesBeforeTheCheckIn()
    {
        var context = await _world.ContextAsync();
        var order = new GuestHostExtraOrder
        {
            OrgId = context.OrgId,
            BookingId = context.BookingId,
            ExtraId = Guid.NewGuid(),
            Name = "Colazione",
            Quantity = 1,
            Amount = 15m,
            Currency = "EUR",
            Status = GuestHostExtraStatus.ReadyToPay,
            ApprovedAt = GuestPortalTestWorld.Now.UtcDateTime,
            PaymentDueAt = GuestPortalTestWorld.Now.UtcDateTime.AddHours(15),
        };
        _world.Db.GuestHostExtraOrders.Add(order);
        await _world.Db.SaveChangesAsync();

        var overview = await Overview().GetAsync(context);

        var services = Assert.Single(overview!.Sections, s => s.Key == GuestPortalSectionKeys.Services);
        Assert.Equal((GuestPortalSectionStates.Attention, 1), (services.State, services.Badge));
        Assert.Equal((ExtraPaymentNextStep.PayKey, GuestPortalSectionKeys.Services, "extras"), (overview.NextStep!.Key, overview.NextStep.Section, overview.NextStep.Panel));
        Assert.Equal(order.Id.ToString("D"), overview.NextStep.Params!["orderId"]);
    }

    [Fact]
    public async Task GetAsync_InstantExtraInTheCart_AsksForPaymentOnlyWithTheCart()
    {
        var context = await _world.ContextAsync();
        _world.Db.GuestHostExtraOrders.Add(new GuestHostExtraOrder
        {
            OrgId = context.OrgId,
            BookingId = context.BookingId,
            ExtraId = Guid.NewGuid(),
            Name = "Colazione",
            Quantity = 2,
            Amount = 24m,
            Currency = "EUR",
            Status = GuestHostExtraStatus.ReadyToPay,
        });
        await _world.Db.SaveChangesAsync();
        var cart = new TestFeatureFlags(FeatureFlags.GuestPortal, FeatureFlags.GuestPortalRedesign, FeatureFlags.GuestExtrasCart);

        var without = await Overview().GetAsync(context);
        var with = await _world.OverviewService(sections: Sections(cart), nextSteps: Steps(cart), flags: cart).GetAsync(context);

        Assert.NotEqual(1, Assert.Single(without!.Sections, s => s.Key == GuestPortalSectionKeys.Services).Badge);
        var services = Assert.Single(with!.Sections, s => s.Key == GuestPortalSectionKeys.Services);
        Assert.Equal((GuestPortalSectionStates.Attention, 1), (services.State, services.Badge));
    }

    private GuestPortalOverviewService Overview() =>
        _world.OverviewService(sections: Sections(_flags), nextSteps: Steps(_flags), flags: _flags);

    private IGuestPortalSection[] Sections(IFeatureFlags flags) =>
    [
        new StayPortalSection(),
        new CheckInPortalSection(flags, _world.Clock),
        new ServicesPortalSection(flags, _world.Db, new GuestSupplierOrders(_world.Db, _world.Clock)),
    ];

    private IGuestPortalNextStep[] Steps(IFeatureFlags flags) =>
    [
        new StayOverviewNextStep(),
        new CheckInNextStep(flags, _world.Clock),
        new ExtraPaymentNextStep(flags, _world.Db),
    ];
}
