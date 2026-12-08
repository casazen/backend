using Casazen.Core.Entities;
using Casazen.Core.Enums;
using Casazen.Core.Regulatory.GuestRegistration;
using Casazen.Core.Services;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Casazen.Web.DTOs.Alloggiati;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class SwissStayGuestNotificationTests : IDisposable
{
    private static readonly DateOnly Day = SwissNotificationTestWorld.Day;

    private readonly SwissNotificationTestWorld _world = new();

    public void Dispose() => _world.Dispose();

    private AlloggiatiWebService Alloggiati() =>
        new(_world.Db, NullLogger<AlloggiatiWebService>.Instance, _world.Clock, swissPlaces: new PropertySwissPlaceResolver(_world.Db));

    private TicinoNotificationService Ticino() => new(_world.Db, _world.Clock, new PropertySwissPlaceResolver(_world.Db));

    private ComplianceWizardService Wizard(bool withNotifications = true) =>
        new(
            _world.Db,
            Alloggiati(),
            Mock.Of<IStayLifecycleService>(),
            Mock.Of<ITouristTaxQuoteService>(),
            Mock.Of<IPropertyComplianceStatusService>(),
            NullLogger<ComplianceWizardService>.Instance,
            _world.Clock,
            featureFlags: _world.Flags.Object,
            ticinoNotifications: withNotifications ? Ticino() : null,
            swissNotifications: withNotifications ? _world.Service() : null);

    [Theory]
    [InlineData("TI", GuestNotificationKind.Ticino)]
    [InlineData("SH", GuestNotificationKind.SwissCanton)]
    public async Task GetStatus_SwissStayWithTheDataItsNotificationAsks_IsCompleteWithoutTheAlloggiatiRecord(string canton, GuestNotificationKind kind)
    {
        var stay = _world.AddStay(_world.AddProperty(canton));
        _world.AddGuest(stay);

        var status = await Alloggiati().GetStatusAsync(stay.Id);

        Assert.Equal(AlloggiatiWebStatus.NotDue, status.Status);
        Assert.Equal(kind, status.GuestNotification);
        Assert.True(status.DataComplete);
        Assert.True(await Alloggiati().IsStayDataCompleteAsync(stay.Id));
        Assert.Equal(kind, AlloggiatiStatusDto.From(status).GuestNotification);
    }

    [Theory]
    [InlineData("TI")]
    [InlineData("SH")]
    public async Task GetStatus_SwissStayWithoutTheNationalityOrAGuestOfTheBooking_IsIncomplete(string canton)
    {
        var property = _world.AddProperty(canton);
        var noNationality = _world.AddStay(property);
        _world.AddGuest(noNationality, nationalityCode: null, nationalityName: "");
        var guestMissing = _world.AddStay(property, guests: 2);
        _world.AddGuest(guestMissing);

        Assert.False((await Alloggiati().GetStatusAsync(noNationality.Id)).DataComplete);
        Assert.False((await Alloggiati().GetStatusAsync(guestMissing.Id)).DataComplete);
        Assert.False(await Alloggiati().IsStayDataCompleteAsync(noNationality.Id));
    }

    [Fact]
    public async Task GetStatus_ItalianStay_KeepsTheAlloggiatiRecordAsItsMeasure()
    {
        var stay = _world.AddStay(_world.AddProperty("TI", country: "IT"));
        _world.AddGuest(stay);

        var status = await Alloggiati().GetStatusAsync(stay.Id);

        Assert.Equal(GuestNotificationKind.Alloggiati, status.GuestNotification);
        Assert.NotEqual(AlloggiatiWebStatus.NotDue, status.Status);
        Assert.False(status.DataComplete);
        Assert.False(await Alloggiati().IsStayDataCompleteAsync(stay.Id));
    }

    [Fact]
    public async Task CheckoutWizard_TicinoStay_HasTheNotificationOfTheArrivalDayInsteadOfAlloggiati()
    {
        var property = _world.AddProperty("TI");
        var stay = _world.AddStay(property);
        _world.AddGuest(stay);

        var open = await Wizard().GetCheckoutWizardAsync(stay.Id);

        Assert.Equal(new CheckoutGuestNotification(GuestNotificationKind.Ticino, SwissStayNotificationState.ToNotify, Day, open.GuestNotification!.DueAtUtc), open.GuestNotification);
        Assert.NotNull(open.GuestNotification.DueAtUtc);
        var step = Assert.Single(open.Steps, s => s.Id == CheckoutWizardSteps.Alloggiati);
        Assert.Equal(("CheckoutStepGuestNotification", "warning", "CheckoutSwissNotificationNotDone", false), (step.LabelKey, step.Status, step.MessageKey, step.Blocker));

        await Ticino().DeclareDayAsync(property.Id, Day, "auth0|host");
        var declared = await Wizard().GetCheckoutWizardAsync(stay.Id);

        Assert.Equal(SwissStayNotificationState.Notified, declared.GuestNotification!.SwissState);
        var done = Assert.Single(declared.Steps, s => s.Id == CheckoutWizardSteps.Alloggiati);
        Assert.Equal(("CheckoutStepGuestNotification", "complete", (string?)null), (done.LabelKey, done.Status, done.MessageKey));
    }

    [Fact]
    public async Task CheckoutWizard_OtherCanton_FollowsTheDutyAndTheDeclarationOfTheDay()
    {
        var org = _world.AddOrg();
        var required = _world.AddProperty("SH", org);
        var ask = _world.AddProperty("ZH", org);
        var notRequired = _world.AddProperty("SH", org, choice: GuestNotificationOverride.NotRequired);
        var stays = new[] { required, ask, notRequired }.Select(p => _world.AddStay(p)).ToList();

        Assert.Equal(SwissStayNotificationState.ToNotify, (await Wizard().GetCheckoutWizardAsync(stays[0].Id)).GuestNotification!.SwissState);
        Assert.Equal(SwissStayNotificationState.Unknown, (await Wizard().GetCheckoutWizardAsync(stays[1].Id)).GuestNotification!.SwissState);
        var exempt = await Wizard().GetCheckoutWizardAsync(stays[2].Id);
        Assert.Equal(SwissStayNotificationState.NotRequired, exempt.GuestNotification!.SwissState);
        Assert.Equal("complete", Assert.Single(exempt.Steps, s => s.Id == CheckoutWizardSteps.Alloggiati).Status);

        await _world.Service().DeclareDayAsync(required.Id, Day, "auth0|host");
        Assert.Equal(SwissStayNotificationState.Notified, (await Wizard().GetCheckoutWizardAsync(stays[0].Id)).GuestNotification!.SwissState);

        var unknown = await Wizard().GetCheckoutWizardAsync(stays[1].Id);
        var step = Assert.Single(unknown.Steps, s => s.Id == CheckoutWizardSteps.Alloggiati);
        Assert.Equal(("warning", "CheckoutSwissNotificationToCheck", false), (step.Status, step.MessageKey, step.Blocker));
    }

    [Fact]
    public async Task CheckoutWizard_OtherCanton_WhileTheRegimesAreOffOrWithoutTheServices_IsUnknownNeverToNotify()
    {
        var stay = _world.AddStay(_world.AddProperty("SH"));

        _world.RegimesOn = false;
        Assert.Equal(SwissStayNotificationState.Unknown, (await Wizard().GetCheckoutWizardAsync(stay.Id)).GuestNotification!.SwissState);

        _world.RegimesOn = true;
        Assert.Equal(SwissStayNotificationState.Unknown, (await Wizard(withNotifications: false).GetCheckoutWizardAsync(stay.Id)).GuestNotification!.SwissState);
    }

    [Fact]
    public async Task CheckoutWizard_ItalianStay_KeepsTheAlloggiatiStep()
    {
        var stay = _world.AddStay(_world.AddProperty("TI", country: "IT"));

        var state = await Wizard().GetCheckoutWizardAsync(stay.Id);

        Assert.Equal(new CheckoutGuestNotification(GuestNotificationKind.Alloggiati, null, Day, null), state.GuestNotification);
        var step = Assert.Single(state.Steps, s => s.Id == CheckoutWizardSteps.Alloggiati);
        Assert.Equal("CheckoutStepAlloggiati", step.LabelKey);
        Assert.Equal("CheckoutAlloggiatiNotSent", step.MessageKey);
    }
}
