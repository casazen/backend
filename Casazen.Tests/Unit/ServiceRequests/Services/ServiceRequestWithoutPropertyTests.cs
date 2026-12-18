using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Email.Templates;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.ServiceRequests.Services;

public class ServiceRequestWithoutPropertyTests
{
    private const string MeetingPoint = "Piazza del Duomo, davanti alla fontana";

    [Fact]
    public async Task CreateAsync_WithoutProperty_MarketplaceSupplier_KeepsThePlaceAndTheMarketplaceSurcharge()
    {
        using var s = await Casazen.Tests.Unit.Services.ServiceRequestScenario.CreateAsync(snapshotMarketplaceTerms: true);

        var created = await s.Service.CreateAsync(Command(s, location: $"  {MeetingPoint}  "));

        var saved = await s.ReadAsync(created.Id);
        Assert.Null(saved.PropertyId);
        Assert.Null(saved.BookingId);
        Assert.Equal(MeetingPoint, saved.Location);
        Assert.Equal(10m, saved.HostSurchargePercent);
        Assert.Equal(ServiceRequestPaymentMode.Online, saved.PaymentMode);
    }

    [Fact]
    public async Task CreateAsync_WithoutProperty_TheHostsOwnSupplier_HasNoSurcharge_EvenIfAssignedToOtherProperties()
    {
        using var s = await Casazen.Tests.Unit.Services.ServiceRequestScenario.CreateAsync(snapshotMarketplaceTerms: true);
        var profile = await s.Db.SupplierProfiles.SingleAsync(p => p.OrgId == s.SupplierOrgId);
        profile.GuestPortalMarketplaceEnabled = false;
        s.Db.TrustedSuppliers.Add(new TrustedSupplier
        {
            OrgId = s.HostOrgId,
            SupplierOrgId = s.SupplierOrgId,
            AssignedPropertyIds = [s.PropertyId],
            HostOrigin = true,
            CreatedAt = DateTime.UtcNow,
        });
        await s.Db.SaveChangesAsync();

        var created = await s.Service.CreateAsync(Command(s, location: MeetingPoint));

        Assert.Equal(0m, (await s.ReadAsync(created.Id)).HostSurchargePercent);
    }

    [Fact]
    public async Task CreateAsync_WithoutProperty_TheCurrencyIsTheOneOfTheOrgsShortRentHouses()
    {
        using var s = await Casazen.Tests.Unit.Services.ServiceRequestScenario.CreateAsync();
        (await s.Db.Properties.SingleAsync(p => p.Id == s.PropertyId)).Currency = "CHF";
        (await s.Db.SupplierProfiles.SingleAsync(p => p.OrgId == s.SupplierOrgId)).Currency = "CHF";
        await s.Db.SaveChangesAsync();

        var created = await s.Service.CreateAsync(Command(s, location: MeetingPoint));

        Assert.Equal("CHF", (await s.ReadAsync(created.Id)).Currency);
    }

    [Theory]
    [InlineData(ServiceCategories.Cleaning)]
    [InlineData(ServiceCategories.Laundry)]
    [InlineData(ServiceCategories.Rental)]
    public async Task CreateAsync_WithoutProperty_AJobOnSiteDeliveredOrHandedOver_NeedsAPlace(string category)
    {
        using var s = await Casazen.Tests.Unit.Services.ServiceRequestScenario.CreateAsync();

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => s.Service.CreateAsync(Command(s, category: category, location: "   ")));

        Assert.Equal(ServiceRequestErrorCodes.LocationRequired, ex.Code);
    }

    [Theory]
    [InlineData(ServiceCategories.Excursions)]
    [InlineData(ServiceCategories.Events)]
    public async Task CreateAsync_WithoutProperty_AGuestServiceOrAnEvent_NeedsNoPlace(string category)
    {
        using var s = await Casazen.Tests.Unit.Services.ServiceRequestScenario.CreateAsync();

        var created = await s.Service.CreateAsync(Command(s, category: category, location: null));

        var saved = await s.ReadAsync(created.Id);
        Assert.Null(saved.PropertyId);
        Assert.Null(saved.Location);
    }

    [Fact]
    public async Task CreateAsync_WithoutProperty_APlaceTooLong_IsRefused()
    {
        using var s = await Casazen.Tests.Unit.Services.ServiceRequestScenario.CreateAsync();

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() =>
            s.Service.CreateAsync(Command(s, location: new string('x', ServiceRequestLocation.MaxLength + 1))));

        Assert.Equal(ServiceRequestErrorCodes.LocationInvalid, ex.Code);
    }

    [Fact]
    public async Task CreateAsync_ABookingWithoutProperty_IsRefused()
    {
        using var s = await Casazen.Tests.Unit.Services.ServiceRequestScenario.CreateAsync();

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() =>
            s.Service.CreateAsync(Command(s, location: MeetingPoint) with { BookingId = s.BookingId }));

        Assert.Equal(ServiceRequestErrorCodes.BookingRequiresProperty, ex.Code);
    }

    [Fact]
    public async Task CreateAsync_ALongRentRequestWithoutProperty_IsRefused()
    {
        using var s = await Casazen.Tests.Unit.Services.ServiceRequestScenario.CreateAsync();

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() =>
            s.Service.CreateAsync(Command(s, location: MeetingPoint) with { RentalContext = ServiceRequestRentalContext.LongRent }));

        Assert.Equal(ServiceRequestErrorCodes.PropertyRequired, ex.Code);
    }

    [Fact]
    public async Task CreateAsync_WithProperty_ThePlaceIsIgnored()
    {
        using var s = await Casazen.Tests.Unit.Services.ServiceRequestScenario.CreateAsync();

        var created = await s.Service.CreateAsync(Command(s, location: MeetingPoint) with { PropertyId = s.PropertyId });

        var saved = await s.ReadAsync(created.Id);
        Assert.Equal(s.PropertyId, saved.PropertyId);
        Assert.Null(saved.Location);
    }

    [Fact]
    public async Task WithoutProperty_TheSupplierReadsThePlace_AndTheHostsOfTheOrgAreTold()
    {
        using var s = await Casazen.Tests.Unit.Services.ServiceRequestScenario.CreateAsync();

        var created = await s.Service.CreateAsync(Command(s, location: MeetingPoint));

        var email = Assert.Single(s.Emails.Snapshot(), e => e.Template == EmailTemplates.Names.ServiceRequestCreated);
        Assert.Contains("Piazza del Duomo", email.Content.HtmlBody);
        var view = await s.Reader.GetAsync(created.Id, s.SupplierOrgId);
        Assert.NotNull(view);
        Assert.Equal(MeetingPoint, view.Location.Place);
        Assert.Null(view.Location.PropertyId);

        s.ForgetNotifications();
        await s.Service.TakeAsync(created.Id, s.SupplierOrgId, Casazen.Tests.Unit.Services.ServiceRequestScenario.SupplierUserId);

        var push = Assert.Single(s.Pushes);
        Assert.Equal(PushAudience.OrgHosts(s.HostOrgId), push.Audience);
        Assert.Equal(PushRoutes.HostServiceRequest(created.Id), push.Payload.Route);
    }

    private static CreateServiceRequestCommand Command(
        Casazen.Tests.Unit.Services.ServiceRequestScenario s,
        string category = ServiceCategories.Cleaning,
        string? location = MeetingPoint) =>
        new(
            s.HostOrgId,
            Casazen.Tests.Unit.Services.ServiceRequestScenario.HostUserId,
            null,
            null,
            s.SupplierOrgId,
            category,
            ServiceRequestUrgency.Normal,
            null,
            false,
            ServiceRequestRentalContext.ShortRent,
            ScheduledStartUtc: Casazen.Tests.Unit.Services.ServiceRequestScenario.FridayAt10,
            DurationMinutes: Casazen.Tests.Unit.Services.ServiceRequestScenario.ServiceMinutes,
            Location: location);
}
