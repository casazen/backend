using Casazen.Core.Bookings;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Http;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class BookingServiceTests
{
    private readonly Mock<IBookingRepository> _mockRepository;
    private readonly Mock<IGuestRepository> _mockGuestRepository = new();
    private readonly Mock<ICheckoutHoldExpiryService> _mockHoldExpiry = new();
    private readonly Mock<IPropertyRepository> _mockPropertyRepository = new();
    private readonly Mock<IOrgService> _mockOrgService = new();
    private readonly Mock<ITouristTaxQuoteService> _mockTouristTax = new();
    private readonly Mock<IStripeService> _mockStripe = new();
    private readonly Mock<IPricingAdapterService> _mockPricing = new();
    private readonly RecordingEmailQueue _emails = new();
    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);
    private readonly BookingService _service;
    private readonly DemoBookingSite _site = new();

    public BookingServiceTests()
    {
        _mockRepository = new Mock<IBookingRepository>();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DirectBooking:ConsentVersion"] = "2026-06-direct-checkout-v1",
                ["DirectBooking:PendingTtlMinutes"] = "15",
                ["DirectBooking:OnSiteMaxNights"] = "14",
                ["Stripe:PublishableKey"] = "pk_test",
            })
            .Build();

        _service = new BookingService(
            _mockRepository.Object,
            _mockPropertyRepository.Object,
            _mockOrgService.Object,
            _mockGuestRepository.Object,
            _mockTouristTax.Object,
            _mockStripe.Object,
            new Mock<IPaymentRepository>().Object,
            CreatePropertyICalSyncService(_db, configuration),
            configuration,
            new Mock<ILogger<BookingService>>().Object,
            _mockHoldExpiry.Object,
            new OnSiteRequestNotifier(
                _db, _emails, EmailTestHelpers.Links(), Mock.Of<ILogger<OnSiteRequestNotifier>>()),
            _mockPricing.Object,
            NoChannelManager.Instance,
            NoDayRules.Instance, demoSite: _site);
        _mockPricing
            .Setup(s => s.GetAppliedNightlyPricesAsync(It.IsAny<Guid>(), It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<DateOnly, decimal>());
    }

    private static PropertyICalSyncService CreatePropertyICalSyncService(AppDbContext db, IConfiguration configuration)
    {
        return ICalTestServices.PropertySync(db, Mock.Of<ISafeExternalHttpClient>(), configuration);
    }

    [Fact]
    public async Task CreateDirectBookingAsync_WithInvalidPaymentOption_RejectsBeforePersisting()
    {
        var input = new DirectBookingCreateInput(
            Guid.NewGuid(),
            TimeProvider.System.TodayInRome().AddDays(10),
            TimeProvider.System.TodayInRome().AddDays(12),
            1,
            0,
            new DirectBookingGuestInput(
                "Ada",
                "Lovelace",
                "ada@example.com",
                null,
                "IT"),
            "2026-06-direct-checkout-v1",
            "127.0.0.1",
            null,
            (PaymentOption)999);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() =>
            _service.CreateDirectBookingAsync(input));

        Assert.Equal(DirectBookingErrorCodes.InvalidPaymentOption, ex.Code);
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Booking>()), Times.Never);
        _mockHoldExpiry.Verify(x => x.ExpireOverlappingHoldsAsync(
            It.IsAny<Guid>(),
            It.IsAny<DateTime>(),
            It.IsAny<DateTime>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateDirectBookingAsync_OnSiteStayLongerThanConfiguredMaxNights_Throws422RuleBeforePersisting()
    {
        var property = new Property
        {
            OrgId = Guid.NewGuid(),
            IsActive = true,
            ComplianceStatus = Core.Entities.Enums.PropertyComplianceStatus.Active,
            MaxGuests = 4,
            NightlyRate = 100m,
        };
        _mockPropertyRepository.Setup(x => x.GetByIdAsync(property.Id)).ReturnsAsync(property);
        _mockOrgService.Setup(x => x.GetByIdAsync(property.OrgId)).ReturnsAsync(new OrgEntity
        {
            PlanTier = PlanTier.Pro,
            SubscriptionId = $"sub_test_{Guid.NewGuid():N}",
            SubscriptionStatus = SubscriptionStatus.Active,
            Id = property.OrgId,
            StripeConnectedAccountId = "acct_onsite",
            ConnectChargesEnabled = true,
        });
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => _service.CreateDirectBookingAsync(OnSiteInput(
            property.Id, checkIn, checkIn.AddDays(15))));

        Assert.Equal(OnSiteRequestErrorCodes.TooManyNights, ex.Code);
        Assert.Equal("OnSiteRequestTooManyNights", ex.MessageKey);
        Assert.Equal(14, Assert.Single(ex.MessageArgs));
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Booking>()), Times.Never);
        _mockGuestRepository.Verify(x => x.AddAsync(It.IsAny<Guest>()), Times.Never);
        Assert.Empty(_emails.Queued);
    }

    [Fact]
    public async Task CreateDirectBookingAsync_OnSiteWithinMaxNights_StaysPendingWithEmailTokenAndQueuesConfirmationEmail()
    {
        var property = new Property
        {
            OrgId = Guid.NewGuid(),
            Name = "Villa Rosa",
            IsActive = true,
            ComplianceStatus = Core.Entities.Enums.PropertyComplianceStatus.Active,
            MaxGuests = 4,
            NightlyRate = 100m,
        };
        var org = new OrgEntity
        {
            PlanTier = PlanTier.Pro,
            SubscriptionId = $"sub_test_{Guid.NewGuid():N}",
            SubscriptionStatus = SubscriptionStatus.Active,
            Id = property.OrgId,
            Slug = "villa-rosa",
            StripeConnectedAccountId = "acct_onsite",
            ConnectChargesEnabled = true,
        };
        _mockPropertyRepository.Setup(x => x.GetByIdAsync(property.Id)).ReturnsAsync(property);
        _mockOrgService.Setup(x => x.GetByIdAsync(property.OrgId)).ReturnsAsync(org);
        _mockTouristTax
            .Setup(x => x.QuoteAsync(It.IsAny<TouristTaxComune>(), It.IsAny<TouristTaxStay>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TouristTaxQuote(TouristTaxQuoteStatus.RateUnavailable, null, 14, 0, false, [], []));
        _mockRepository.Setup(x => x.IsAvailableAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>()))
            .ReturnsAsync(true);
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>())).ReturnsAsync((Booking b) =>
        {
            _db.Bookings.Add(b);
            _db.SaveChanges();
            return b;
        });
        _db.Orgs.Add(org);
        _db.Properties.Add(property);
        await _db.SaveChangesAsync();
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var result = await _service.CreateDirectBookingAsync(OnSiteInput(property.Id, checkIn, checkIn.AddDays(14)));

        var stored = await _db.Bookings.AsNoTracking().SingleAsync(b => b.Id == result.BookingId);
        Assert.Equal(BookingStatus.Pending, stored.Status);
        Assert.Equal(PaymentOption.OnSite, stored.PaymentOption);
        Assert.Null(stored.GuestEmailVerifiedAt);
        _mockRepository.Verify(x => x.UpdateAsync(It.IsAny<Booking>()), Times.Never);
        _mockGuestRepository.Verify(x => x.AddAsync(It.IsAny<Guest>()), Times.Never);
        Assert.Equal("guest@example.com", (await _db.Guests.AsNoTracking().SingleAsync(g => g.Id == stored.GuestId)).Email);
        Assert.InRange(stored.RequestExpiresAt!.Value, DateTime.UtcNow.AddMinutes(14), DateTime.UtcNow.AddMinutes(16));
        Assert.Equal(stored.RequestExpiresAt, result.OnSiteRequestExpiresAt);

        var email = Assert.Single(_emails.Queued);
        Assert.Equal("guest@example.com", email.To);
        Assert.Equal("onsite-request-received", email.Template);
        var link = System.Text.RegularExpressions.Regex.Match(
            email.Content.HtmlBody,
            $"href=\"{EmailTestHelpers.PublicSiteBaseUrl}/book/villa-rosa/requests/{stored.Id:D}/confirm\\?token=([A-Za-z0-9_-]+)\"");
        Assert.True(link.Success, "confirmation link missing");
        Assert.NotEqual(link.Groups[1].Value, stored.GuestEmailVerificationTokenHash);
        Assert.True(OnSiteRequests.EmailVerificationTokenMatches(stored.GuestEmailVerificationTokenHash, link.Groups[1].Value));
        Assert.False(string.IsNullOrWhiteSpace(result.CheckoutToken));
        Assert.NotEqual(result.CheckoutToken, stored.CheckoutTokenHash);
        Assert.True(CheckoutOutcomes.TokenMatches(stored.CheckoutTokenHash, result.CheckoutToken));
    }

    [Fact]
    public async Task CreateDirectBookingAsync_PastCheckIn_Throws422WithoutStoringBookingOrGuest()
    {
        var property = ConnectReadyProperty();
        var yesterday = TimeProvider.System.TodayInRome().AddDays(-1);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => _service.CreateDirectBookingAsync(
            DirectInput(property.Id, yesterday, yesterday.AddDays(3), PaymentOption.Immediate)));

        Assert.Equal(DirectBookingErrorCodes.InvalidStay, ex.Code);
        _mockGuestRepository.Verify(x => x.AddAsync(It.IsAny<Guest>()), Times.Never);
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Booking>()), Times.Never);
    }

    [Fact]
    public async Task CreateDirectBookingAsync_ValidStay_SavesTheGuestSnapshotWithTheBookingInOneInsert()
    {
        var property = ConnectReadyProperty();
        Booking? inserted = null;
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>()))
            .Callback((Booking b) => inserted = b)
            .ReturnsAsync((Booking b) => b);
        _mockStripe
            .Setup(x => x.CreateConnectedAccountPaymentIntentAsync(
                It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .ReturnsAsync(new Stripe.PaymentIntent { Id = "pi_bk18", ClientSecret = "pi_bk18_secret" });
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        await _service.CreateDirectBookingAsync(DirectInput(property.Id, checkIn, checkIn.AddDays(3), PaymentOption.Immediate));

        Assert.NotNull(inserted);
        Assert.Equal(inserted.GuestId, inserted.Guest.Id);
        Assert.Equal("guest@example.com", inserted.Guest.Email);
        Assert.Equal(property.OrgId, inserted.Guest.OrgId);
        _mockGuestRepository.Verify(x => x.AddAsync(It.IsAny<Guest>()), Times.Never);
        _mockRepository.Verify(x => x.DiscardCheckoutAttemptAsync(It.IsAny<Guid>()), Times.Never);
    }

    /// <summary>
    /// PROOF TEST: privacy rule (E27/F01/US01/T01, NF-123). What the checkout sent as the attribution is stored as marketing tokens and a host name only: the
    /// link of the agency makes the booking one of the site of the agency, an e-mail address or a query that came with it is dropped, the referrer is reduced to
    /// its host, and the booking itself is never refused for it.
    /// </summary>
    [Fact]
    public async Task CreateDirectBookingAsync_Attribution_IsStoredSanitized_NoPersonalData_AndTheBookingStaysDirect()
    {
        var property = ConnectReadyProperty();
        Booking? inserted = null;
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>()))
            .Callback((Booking b) => inserted = b)
            .ReturnsAsync((Booking b) => b);
        _mockStripe
            .Setup(x => x.CreateConnectedAccountPaymentIntentAsync(
                It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .ReturnsAsync(new Stripe.PaymentIntent { Id = "pi_attribution", ClientSecret = "pi_attribution_secret" });
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);
        var input = DirectInput(property.Id, checkIn, checkIn.AddDays(3), PaymentOption.Immediate) with
        {
            Attribution = new BookingAttributionInput(
                "Agency-Site",
                "https://www.agenzia.it/case?nome=Mario",
                "mario.rossi@example.com",
                "https://www.agenzia.it:8443/case/trullo?email=mario@example.com"),
        };

        await _service.CreateDirectBookingAsync(input);

        Assert.NotNull(inserted);
        Assert.Equal(BookingSource.Direct, inserted.Source);
        Assert.Equal(("agency-site", null, null, "www.agenzia.it"), (inserted.AttributionSource, inserted.AttributionMedium, inserted.AttributionCampaign, inserted.AttributionReferrerHost));
        Assert.Equal(BookingOrigin.AgencySite, BookingOrigins.Of(inserted));
    }

    [Fact]
    public async Task CreateDirectBookingAsync_WithoutAttribution_StoresNone_AndTheBookingIsOfCasaZenOwnSite()
    {
        var property = ConnectReadyProperty();
        Booking? inserted = null;
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>()))
            .Callback((Booking b) => inserted = b)
            .ReturnsAsync((Booking b) => b);
        _mockStripe
            .Setup(x => x.CreateConnectedAccountPaymentIntentAsync(
                It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .ReturnsAsync(new Stripe.PaymentIntent { Id = "pi_no_attribution", ClientSecret = "pi_no_attribution_secret" });
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        await _service.CreateDirectBookingAsync(DirectInput(property.Id, checkIn, checkIn.AddDays(3), PaymentOption.Immediate));

        Assert.NotNull(inserted);
        Assert.Equal((null, null, null, null), (inserted.AttributionSource, inserted.AttributionMedium, inserted.AttributionCampaign, inserted.AttributionReferrerHost));
        Assert.Equal(BookingOrigin.CasaZenSite, BookingOrigins.Of(inserted));
    }

    [Fact]
    public async Task CreateDirectBookingAsync_DatesTakenConcurrently_ThrowsConflictWithoutSavingTheGuest()
    {
        var property = ConnectReadyProperty();
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>()))
            .ThrowsAsync(new InvalidOperationException("Property not available for selected dates"));
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var ex = await Assert.ThrowsAsync<DomainConflictException>(() => _service.CreateDirectBookingAsync(
            DirectInput(property.Id, checkIn, checkIn.AddDays(3), PaymentOption.Immediate)));

        Assert.Equal(BookingErrorCodes.DatesUnavailable, ex.Code);
        _mockGuestRepository.Verify(x => x.AddAsync(It.IsAny<Guest>()), Times.Never);
        _mockGuestRepository.Verify(x => x.DeleteAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Theory]
    [InlineData(PaymentOption.Immediate)]
    [InlineData(PaymentOption.OnCancellationDeadline)]
    public async Task CreateDirectBookingAsync_StripeFailsToStartThePayment_DiscardsTheAttemptWithItsGuest(PaymentOption option)
    {
        var property = ConnectReadyProperty();
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>())).ReturnsAsync((Booking b) => b);
        var stripeDown = new Stripe.StripeException("Stripe unavailable");
        _mockStripe
            .Setup(x => x.CreateConnectedAccountPaymentIntentAsync(
                It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .ThrowsAsync(stripeDown);
        _mockStripe
            .Setup(x => x.CreateConnectedAccountSetupIntentAsync(
                It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ThrowsAsync(stripeDown);
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        await Assert.ThrowsAsync<PaymentProcessingException>(() => _service.CreateDirectBookingAsync(
            DirectInput(property.Id, checkIn, checkIn.AddDays(3), option)));

        _mockRepository.Verify(x => x.DiscardCheckoutAttemptAsync(It.IsAny<Guid>()), Times.Once);
        _mockRepository.Verify(x => x.UpdateAsync(It.IsAny<Booking>()), Times.Never);
    }

    [Fact]
    public async Task CreateDirectBookingAsync_DiscardFailsAfterStripeFailure_StillThrowsThePaymentError()
    {
        var property = ConnectReadyProperty();
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>())).ReturnsAsync((Booking b) => b);
        _mockRepository.Setup(x => x.DiscardCheckoutAttemptAsync(It.IsAny<Guid>()))
            .ThrowsAsync(new TimeoutException("database unavailable"));
        _mockStripe
            .Setup(x => x.CreateConnectedAccountPaymentIntentAsync(
                It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .ThrowsAsync(new Stripe.StripeException("Stripe unavailable"));
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        await Assert.ThrowsAsync<PaymentProcessingException>(() => _service.CreateDirectBookingAsync(
            DirectInput(property.Id, checkIn, checkIn.AddDays(3), PaymentOption.Immediate)));
    }

    [Fact]
    public async Task CreateDirectBookingAsync_DeferredPaymentWithArrivalTomorrow_Throws422RuleBeforePersisting()
    {
        var property = ConnectReadyProperty();
        var checkIn = TimeProvider.System.TodayInRome().AddDays(1);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => _service.CreateDirectBookingAsync(
            DirectInput(property.Id, checkIn, checkIn.AddDays(10), PaymentOption.OnCancellationDeadline)));

        Assert.Equal(DirectBookingErrorCodes.DeferredPaymentUnavailable, ex.Code);
        Assert.Equal("DirectBookingDeferredPaymentUnavailable", ex.MessageKey);
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Booking>()), Times.Never);
        _mockGuestRepository.Verify(x => x.AddAsync(It.IsAny<Guest>()), Times.Never);
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_PropertyWithCancellationPolicy_ChargesTheDeferredPaymentOnItsLastFullRefundDay()
    {
        var property = ConnectReadyProperty();
        property.CancellationPolicy = new CancellationPolicy { Name = "Moderata", FullRefundHours = 14 * 24 };
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var quote = await _service.QuoteDirectBookingAsync(
            new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(3), 2, 0));

        Assert.Equal(checkIn.AddDays(-15), quote.FreeRefundDeadline);
        Assert.True(quote.PaymentOptions.DeferredPaymentAvailable);
        Assert.Equal(checkIn.AddDays(-15), quote.PaymentOptions.DeferredChargeDate);
        Assert.Equal(checkIn.AddDays(-15), quote.PaymentOptions.FreeCancellationUntil);
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_PausedProperty_ThrowsNotFound()
    {
        // PC-03, A2-05: a paused property is hidden from new guest bookings, like an inactive or non-compliant one,
        // but stays a normal, active property otherwise (existing bookings untouched, its own host still sees it).
        var property = ConnectReadyProperty();
        property.IsPaused = true;
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var ex = await Assert.ThrowsAsync<NotFoundException>(() => _service.QuoteDirectBookingAsync(
            new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(3), 2, 0)));

        Assert.Equal("PropertyNotFound", ex.MessageKey);
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_ArrivalTomorrowForTenNights_DoesNotOfferTheDeferredPayment()
    {
        var property = ConnectReadyProperty();
        var checkIn = TimeProvider.System.TodayInRome().AddDays(1);

        var quote = await _service.QuoteDirectBookingAsync(
            new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(10), 2, 0));

        Assert.False(quote.PaymentOptions.DeferredPaymentAvailable);
        Assert.Null(quote.PaymentOptions.DeferredChargeDate);
    }

    private static DateTime FridayOnOrAfter(DateTime from)
    {
        var day = from.Date;
        while (day.DayOfWeek != DayOfWeek.Friday)
            day = day.AddDays(1);

        return DateTime.SpecifyKind(day, DateTimeKind.Utc);
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_StayShorterThanTheMinimum_Throws422WithTheMinimum()
    {
        var property = ConnectReadyProperty();
        property.MinNights = 3;
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => _service.QuoteDirectBookingAsync(
            new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(2), 2, 0)));

        Assert.Equal(DirectBookingErrorCodes.MinNightsNotMet, ex.Code);
        Assert.Equal("DirectBookingMinNightsNotMet", ex.MessageKey);
        Assert.Equal(3, Assert.Single(ex.MessageArgs));
        _mockTouristTax.Verify(
            x => x.QuoteAsync(It.IsAny<TouristTaxComune>(), It.IsAny<TouristTaxStay>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(3, 3)]
    [InlineData(3, 4)]
    [InlineData(1, 1)]
    [InlineData(30, 30)]
    public async Task QuoteDirectBookingAsync_StayAtOrAboveTheMinimum_IsPriced(int minNights, int nights)
    {
        var property = ConnectReadyProperty();
        property.MinNights = minNights;
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var quote = await _service.QuoteDirectBookingAsync(
            new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(nights), 2, 0));

        Assert.Equal(nights, quote.Nights);
        Assert.Equal(100m * nights, quote.TotalPrice);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(9)]
    public async Task QuoteDirectBookingAsync_NoMinimum_AnyLengthIsPriced(int nights)
    {
        var property = ConnectReadyProperty();
        Assert.Null(property.MinNights);
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var quote = await _service.QuoteDirectBookingAsync(
            new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(nights), 2, 0));

        Assert.Equal(nights, quote.Nights);
    }

    [Fact]
    public async Task CreateDirectBookingAsync_StayShorterThanTheMinimum_Throws422BeforeAnythingIsStored()
    {
        var property = ConnectReadyProperty();
        property.MinNights = 4;
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => _service.CreateDirectBookingAsync(
            DirectInput(property.Id, checkIn, checkIn.AddDays(3), PaymentOption.Immediate)));

        Assert.Equal(DirectBookingErrorCodes.MinNightsNotMet, ex.Code);
        Assert.Equal(4, Assert.Single(ex.MessageArgs));
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Booking>()), Times.Never);
        _mockRepository.Verify(x => x.AddWithGuestConsentsAsync(It.IsAny<Booking>(), It.IsAny<IReadOnlyList<GuestConsentRecord>>()), Times.Never);
        _mockGuestRepository.Verify(x => x.AddAsync(It.IsAny<Guest>()), Times.Never);
        _mockStripe.Verify(
            x => x.CreateConnectedAccountPaymentIntentAsync(
                It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);
    }

    [Fact]
    public async Task PriceHostStayAsync_StayShorterThanTheMinimum_IsPricedBecauseTheMinimumIsARuleOfTheGuests()
    {
        var property = ConnectReadyProperty();
        property.MinNights = 5;
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var quote = await _service.PriceHostStayAsync(property, checkIn, checkIn.AddDays(1), 2, 0, null);

        Assert.Equal(1, quote.Nights);
        Assert.Equal(100m, quote.TotalPrice);
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_DefaultRules_TotalIsTheNightlyRateTimesTheNightsPlusCleaningAndTax()
    {
        var property = ConnectReadyProperty();
        property.NightlyRate = 123.45m;
        property.CleaningFee = 60m;
        _mockTouristTax
            .Setup(x => x.QuoteAsync(It.IsAny<TouristTaxComune>(), It.IsAny<TouristTaxStay>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TouristTaxQuote(TouristTaxQuoteStatus.Calculated, 8.40m, 1, 1, false, [], []));
        var first = TimeProvider.System.TodayInRome().AddDays(30);

        for (var offset = 0; offset < 14; offset++)
        {
            for (var nights = 1; nights <= 9; nights++)
            {
                var checkIn = first.AddDays(offset);
                var quote = await _service.QuoteDirectBookingAsync(
                    new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(nights), 2, 0));

                var oldBase = property.NightlyRate * nights + property.CleaningFee;
                Assert.Equal(oldBase, quote.BasePrice);
                Assert.Equal(oldBase + 8.40m, quote.TotalPrice);
                Assert.Equal(property.NightlyRate * nights, quote.Lodging.Total);
                Assert.Equal(0, quote.Lodging.WeekendNights);
                Assert.Equal(quote.TotalPrice, StayPricing.Lines(quote)[^1].AmountCents / 100m);
            }
        }
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_WeekendSurcharge_PricesFridayAndSaturdayNightsAndGivesTheTaxThePriceOfEachNight()
    {
        var property = ConnectReadyProperty();
        property.NightlyRate = 100m;
        property.CleaningFee = 40m;
        property.WeekendSurchargePercent = 15m;
        TouristTaxStay? taxStay = null;
        _mockTouristTax
            .Setup(x => x.QuoteAsync(It.IsAny<TouristTaxComune>(), It.IsAny<TouristTaxStay>(), It.IsAny<CancellationToken>()))
            .Callback<TouristTaxComune, TouristTaxStay, CancellationToken>((_, stay, _) => taxStay = stay)
            .ReturnsAsync(new TouristTaxQuote(TouristTaxQuoteStatus.Calculated, 10m, 4, 4, false, [], []));
        var checkIn = FridayOnOrAfter(TimeProvider.System.TodayInRome().AddDays(30)).AddDays(-1);

        var quote = await _service.QuoteDirectBookingAsync(
            new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(4), 2, 0));

        Assert.Equal(2, quote.Lodging.WeekdayNights);
        Assert.Equal(2, quote.Lodging.WeekendNights);
        Assert.Equal(115m, quote.Lodging.WeekendNightlyRate);
        Assert.Equal(2 * 100m + 2 * 115m, quote.Lodging.Total);
        Assert.Equal(quote.Lodging.Total + 40m, quote.BasePrice);
        Assert.Equal(quote.BasePrice + 10m, quote.TotalPrice);
        Assert.NotNull(taxStay);
        Assert.Equal([100m, 115m, 115m, 100m], taxStay.NightlyPrices);
        Assert.Equal(100m, taxStay.NightlyPrice);
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_PriceTheHostConfirmedForADate_IsThePriceOfThatNightAndTheSurchargeDoesNotRaiseIt()
    {
        var property = ConnectReadyProperty();
        property.NightlyRate = 100m;
        property.CleaningFee = 40m;
        property.WeekendSurchargePercent = 15m;
        TouristTaxStay? taxStay = null;
        _mockTouristTax
            .Setup(x => x.QuoteAsync(It.IsAny<TouristTaxComune>(), It.IsAny<TouristTaxStay>(), It.IsAny<CancellationToken>()))
            .Callback<TouristTaxComune, TouristTaxStay, CancellationToken>((_, stay, _) => taxStay = stay)
            .ReturnsAsync(new TouristTaxQuote(TouristTaxQuoteStatus.Calculated, 10m, 4, 4, false, [], []));
        var checkIn = FridayOnOrAfter(TimeProvider.System.TodayInRome().AddDays(30)).AddDays(-1);
        var friday = DateOnly.FromDateTime(checkIn).AddDays(1);
        var sunday = DateOnly.FromDateTime(checkIn).AddDays(3);
        DateOnly? askedFrom = null;
        DateOnly? askedTo = null;
        _mockPricing
            .Setup(s => s.GetAppliedNightlyPricesAsync(property.Id, It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, DateOnly, DateOnly, CancellationToken>((_, from, to, _) => (askedFrom, askedTo) = (from, to))
            .ReturnsAsync(new Dictionary<DateOnly, decimal> { [friday] = 180m, [sunday] = 90m });

        var quote = await _service.QuoteDirectBookingAsync(
            new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(4), 2, 0));

        Assert.Equal(DateOnly.FromDateTime(checkIn), askedFrom);
        Assert.Equal(DateOnly.FromDateTime(checkIn).AddDays(4), askedTo);
        Assert.Equal(100m + 180m + 115m + 90m, quote.Lodging.Total);
        Assert.Equal((1, 1, 4), (quote.Lodging.WeekdayNights, quote.Lodging.WeekendNights, quote.Lodging.Nights));
        Assert.Equal(quote.Lodging.Total + 40m, quote.BasePrice);
        Assert.Equal(quote.BasePrice + 10m, quote.TotalPrice);
        Assert.Equal([100m, 180m, 115m, 90m], taxStay!.NightlyPrices);
        var lines = StayPricing.Lines(quote);
        Assert.Equal(quote.TotalPrice, lines[^1].AmountCents / 100m);
        Assert.Equal(lines[^1].AmountCents, lines.Take(lines.Count - 1).Sum(l => l.AmountCents));
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_NoSurcharge_GivesTheTaxEngineTheOneNightlyRateAsBefore()
    {
        var property = ConnectReadyProperty();
        TouristTaxStay? taxStay = null;
        _mockTouristTax
            .Setup(x => x.QuoteAsync(It.IsAny<TouristTaxComune>(), It.IsAny<TouristTaxStay>(), It.IsAny<CancellationToken>()))
            .Callback<TouristTaxComune, TouristTaxStay, CancellationToken>((_, stay, _) => taxStay = stay)
            .ReturnsAsync(new TouristTaxQuote(TouristTaxQuoteStatus.RateUnavailable, null, 3, 0, false, [], []));
        var checkIn = FridayOnOrAfter(TimeProvider.System.TodayInRome().AddDays(30));

        await _service.QuoteDirectBookingAsync(new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(3), 2, 0));

        Assert.NotNull(taxStay);
        Assert.Equal(100m, taxStay.NightlyPrice);
        Assert.Null(taxStay.NightlyPrices);
    }

    [Fact]
    public async Task CreateDirectBookingAsync_WeekendSurcharge_RecordsAndChargesTheTotalOfTheQuote()
    {
        var property = ConnectReadyProperty();
        property.NightlyRate = 100m;
        property.CleaningFee = 40m;
        property.WeekendSurchargePercent = 15m;
        Booking? inserted = null;
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>()))
            .Callback((Booking b) => inserted = b)
            .ReturnsAsync((Booking b) => b);
        long chargedCents = 0;
        _mockStripe
            .Setup(x => x.CreateConnectedAccountPaymentIntentAsync(
                It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback((string _, long cents, string _, Dictionary<string, string> _) => chargedCents = cents)
            .ReturnsAsync(new Stripe.PaymentIntent { Id = "pi_db03", ClientSecret = "pi_db03_secret" });
        var checkIn = FridayOnOrAfter(TimeProvider.System.TodayInRome().AddDays(30));

        var quote = await _service.QuoteDirectBookingAsync(
            new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(3), 2, 0));
        var result = await _service.CreateDirectBookingAsync(DirectInput(property.Id, checkIn, checkIn.AddDays(3), PaymentOption.Immediate));

        Assert.Equal(370m, quote.TotalPrice);
        Assert.NotNull(inserted);
        Assert.Equal(quote.TotalPrice, inserted.TotalPrice);
        Assert.Equal(quote.BasePrice, inserted.BasePrice);
        Assert.Equal(quote.TotalPrice, result.Amount);
        Assert.Equal(37000, chargedCents);
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_HouseInSwissFrancs_QuotesInFrancsAndAHouseInEurosStaysInEuros()
    {
        var swiss = ConnectReadyProperty();
        swiss.Country = "CH";
        swiss.Currency = StayCurrency.SwissFranc;
        var italian = ConnectReadyProperty();
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var inFrancs = await _service.QuoteDirectBookingAsync(new DirectBookingQuoteInput(swiss.Id, checkIn, checkIn.AddDays(3), 2, 0));
        var inEuros = await _service.QuoteDirectBookingAsync(new DirectBookingQuoteInput(italian.Id, checkIn, checkIn.AddDays(3), 2, 0));

        Assert.Equal("CHF", inFrancs.Currency);
        Assert.Equal("EUR", inEuros.Currency);
        Assert.Equal(inEuros.TotalPrice, inFrancs.TotalPrice);
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_SwissHouse_ChargesTheTaxOfItsCantonAndNeverLooksUpAComune()
    {
        var swiss = ConnectReadyProperty();
        swiss.Country = "CH";
        swiss.Currency = StayCurrency.SwissFranc;
        swiss.SwissMunicipalityCode = "5091";
        _mockTouristTax
            .Setup(x => x.QuoteSwissAsync(
                It.Is<SwissPlaceLookup>(p => p.PropertyId == swiss.Id && p.SwissMunicipalityCode == "5091"),
                It.IsAny<TouristTaxStay>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TouristTaxQuote(TouristTaxQuoteStatus.Calculated, 12.00m, 3, 3, false, [], []) { Switzerland = new SwissStayTouristTaxView("TI", SwissTouristTaxGap.None) });
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var quote = await _service.QuoteDirectBookingAsync(new DirectBookingQuoteInput(swiss.Id, checkIn, checkIn.AddDays(3), 2, 0));

        Assert.Equal(12.00m, quote.TouristTax.Amount);
        Assert.Equal(quote.BasePrice + 12.00m, quote.TotalPrice);
        Assert.Equal(new SwissStayTouristTaxView("TI", SwissTouristTaxGap.None), quote.TouristTax.Switzerland);
        _mockTouristTax.Verify(
            x => x.QuoteAsync(It.IsAny<TouristTaxComune>(), It.IsAny<TouristTaxStay>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_ItalianHouse_KeepsTheRatesOfItsComune()
    {
        var italian = ConnectReadyProperty();
        _mockTouristTax
            .Setup(x => x.QuoteAsync(It.IsAny<TouristTaxComune>(), It.IsAny<TouristTaxStay>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TouristTaxQuote(TouristTaxQuoteStatus.Calculated, 6.00m, 3, 3, false, [], []));
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var quote = await _service.QuoteDirectBookingAsync(new DirectBookingQuoteInput(italian.Id, checkIn, checkIn.AddDays(3), 2, 0));

        Assert.Equal(6.00m, quote.TouristTax.Amount);
        Assert.Null(quote.TouristTax.Switzerland);
        _mockTouristTax.Verify(
            x => x.QuoteSwissAsync(It.IsAny<SwissPlaceLookup>(), It.IsAny<TouristTaxStay>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_CurrencyTheProductDoesNotTake_Throws422BeforeAnyPrice()
    {
        var property = ConnectReadyProperty();
        property.Currency = "USD";
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => _service.QuoteDirectBookingAsync(
            new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(3), 2, 0)));

        Assert.Equal(DirectBookingErrorCodes.CurrencyNotSupported, ex.Code);
    }

    [Theory]
    [InlineData(StayCurrency.SwissFranc, "chf")]
    [InlineData(StayCurrency.Euro, "eur")]
    public async Task CreateDirectBookingAsync_ImmediatePayment_ChargesTheTotalOfTheQuoteInTheCurrencyOfTheProperty(
        string currency, string expectedStripeCurrency)
    {
        var property = ConnectReadyProperty();
        property.Currency = currency;
        property.NightlyRate = 150m;
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>())).ReturnsAsync((Booking b) => b);
        string? chargedCurrency = null;
        long chargedCents = 0;
        _mockStripe
            .Setup(x => x.CreateConnectedAccountPaymentIntentAsync(
                It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .Callback((string _, long cents, string stripeCurrency, Dictionary<string, string> _) =>
            {
                chargedCents = cents;
                chargedCurrency = stripeCurrency;
            })
            .ReturnsAsync(new Stripe.PaymentIntent { Id = "pi_money", ClientSecret = "pi_money_secret" });
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var result = await _service.CreateDirectBookingAsync(DirectInput(property.Id, checkIn, checkIn.AddDays(2), PaymentOption.Immediate));

        Assert.Equal(expectedStripeCurrency, chargedCurrency);
        Assert.Equal(30_000, chargedCents);
        Assert.Equal(currency, result.Currency);
        Assert.Equal(300m, result.Amount);
    }

    [Fact]
    public async Task CreateDirectBookingAsync_MarketingConsentWithAVersion_IsRecordedOnTheGuestAndInTheRegisterInOneInsert()
    {
        var service = NewServiceWithSettings(("Gdpr:MarketingConsentVersion", " marketing-2026-10 "));
        var property = ConnectReadyProperty();
        Booking? insertedBooking = null;
        IReadOnlyList<GuestConsentRecord>? insertedConsents = null;
        _mockRepository.Setup(x => x.AddWithGuestConsentsAsync(It.IsAny<Booking>(), It.IsAny<IReadOnlyList<GuestConsentRecord>>()))
            .Callback((Booking b, IReadOnlyList<GuestConsentRecord> c) =>
            {
                insertedBooking = b;
                insertedConsents = c;
            })
            .ReturnsAsync((Booking b, IReadOnlyList<GuestConsentRecord> _) => b);
        _mockStripe
            .Setup(x => x.CreateConnectedAccountPaymentIntentAsync(
                It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .ReturnsAsync(new Stripe.PaymentIntent { Id = "pi_mk", ClientSecret = "pi_mk_secret" });
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);
        var input = DirectInput(property.Id, checkIn, checkIn.AddDays(3), PaymentOption.Immediate) with
        {
            MarketingConsent = true,
            ConsentIpAddress = "203.0.113.7",
        };

        await service.CreateDirectBookingAsync(input);

        Assert.NotNull(insertedBooking);
        Assert.NotNull(insertedConsents);
        var insertedConsent = Assert.Single(insertedConsents);
        var guest = insertedBooking.Guest;
        Assert.True(guest.MarketingConsent);
        Assert.NotNull(guest.MarketingConsentDate);
        Assert.Equal(guest.Id, insertedConsent.GuestId);
        Assert.Equal(property.OrgId, insertedConsent.OrgId);
        Assert.Equal(GuestConsentPurpose.Marketing, insertedConsent.Purpose);
        Assert.Equal(GuestConsentAction.Granted, insertedConsent.Action);
        Assert.Equal("marketing-2026-10", insertedConsent.Version);
        Assert.Equal(GuestConsentSource.BookingCheckout, insertedConsent.Source);
        Assert.Equal("203.0.113.7", insertedConsent.IpAddress);
        Assert.Equal(guest.MarketingConsentDate, insertedConsent.RecordedAt);
        Assert.Equal(GuestConsentChannelNote.Email, insertedConsent.Note);
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Booking>()), Times.Never);
    }

    [Fact]
    public async Task CreateDirectBookingAsync_MarketingConsentWithoutAVersion_Throws422AndStoresNothing()
    {
        var property = ConnectReadyProperty();
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);
        var input = DirectInput(property.Id, checkIn, checkIn.AddDays(3), PaymentOption.Immediate) with { MarketingConsent = true };

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => _service.CreateDirectBookingAsync(input));

        Assert.Equal(DirectBookingErrorCodes.MarketingConsentUnavailable, ex.Code);
        Assert.Equal("DirectBookingMarketingConsentUnavailable", ex.MessageKey);
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Booking>()), Times.Never);
        _mockRepository.Verify(x => x.AddWithGuestConsentsAsync(It.IsAny<Booking>(), It.IsAny<IReadOnlyList<GuestConsentRecord>>()), Times.Never);
        _mockPropertyRepository.Verify(x => x.GetByIdAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("marketing-2026-10")]
    public async Task CreateDirectBookingAsync_NoMarketingConsent_KeepsTheTodayFlowWhetherOrNotTheTextHasAVersion(string? version)
    {
        var service = version is null
            ? _service
            : NewServiceWithSettings(("Gdpr:MarketingConsentVersion", version));
        var property = ConnectReadyProperty();
        Booking? inserted = null;
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>()))
            .Callback((Booking b) => inserted = b)
            .ReturnsAsync((Booking b) => b);
        _mockStripe
            .Setup(x => x.CreateConnectedAccountPaymentIntentAsync(
                It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()))
            .ReturnsAsync(new Stripe.PaymentIntent { Id = "pi_plain", ClientSecret = "pi_plain_secret" });
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        await service.CreateDirectBookingAsync(DirectInput(property.Id, checkIn, checkIn.AddDays(3), PaymentOption.Immediate));

        Assert.NotNull(inserted);
        Assert.False(inserted.Guest.MarketingConsent);
        Assert.Null(inserted.Guest.MarketingConsentDate);
        _mockRepository.Verify(x => x.AddWithGuestConsentsAsync(It.IsAny<Booking>(), It.IsAny<IReadOnlyList<GuestConsentRecord>>()), Times.Never);
    }

    private BookingService NewServiceWithSettings(params (string Key, string? Value)[] settings)
    {
        var values = new Dictionary<string, string?>
        {
            ["DirectBooking:ConsentVersion"] = "2026-06-direct-checkout-v1",
            ["DirectBooking:PendingTtlMinutes"] = "15",
            ["DirectBooking:OnSiteMaxNights"] = "14",
            ["Stripe:PublishableKey"] = "pk_test",
        };
        foreach (var (key, value) in settings)
            values[key] = value;

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new BookingService(
            _mockRepository.Object,
            _mockPropertyRepository.Object,
            _mockOrgService.Object,
            _mockGuestRepository.Object,
            _mockTouristTax.Object,
            _mockStripe.Object,
            new Mock<IPaymentRepository>().Object,
            CreatePropertyICalSyncService(_db, configuration),
            configuration,
            new Mock<ILogger<BookingService>>().Object,
            _mockHoldExpiry.Object,
            new OnSiteRequestNotifier(
                _db, _emails, EmailTestHelpers.Links(), Mock.Of<ILogger<OnSiteRequestNotifier>>()),
            _mockPricing.Object,
            NoChannelManager.Instance,
            NoDayRules.Instance);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateDirectBookingAsync_DemoOnly_ConfirmsWithoutPaymentsOrEmail(bool sandbox)
    {
        var property = ConnectReadyProperty();
        var org = await _mockOrgService.Object.GetByIdAsync(property.OrgId);
        org!.IsActive = true;
        if (!sandbox)
        {
            org.StripeConnectedAccountId = null;
            org.ConnectChargesEnabled = false;
        }
        _site.Enable(org.Id, [property.Id], sandbox);
        var start = TimeProvider.System.TodayInRome().AddDays(30);
        var input = OnSiteInput(property.Id, start, start.AddDays(2)) with { Guest = DemoBookingSite.SampleGuest };
        if (!sandbox)
            await Assert.ThrowsAsync<DomainConflictException>(() => _service.CreateDirectBookingAsync(input));
        property.IsTestData = true;
        await Assert.ThrowsAsync<DomainConflictException>(() =>
            _service.CreateDirectBookingAsync(input with { PaymentOption = PaymentOption.Immediate }));
        Booking? saved = null;
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>())).ReturnsAsync((Booking b) => saved = b);
        var result = await _service.CreateDirectBookingAsync(input);
        Assert.True(_site.Confirmations.Reader.TryRead(out var bookingId));
        Assert.Equal(saved!.Id, bookingId);
        Assert.Equal(BookingStatus.Confirmed, saved.Status);
        Assert.NotNull(saved.ConfirmedAt);
        Assert.Empty(result.ClientSecret);
        Assert.Null(result.SetupIntentClientSecret);
        Assert.Empty(_emails.Queued);
        _mockStripe.VerifyNoOtherCalls();
    }

    private Property ConnectReadyProperty()
    {
        var property = new Property
        {
            OrgId = Guid.NewGuid(),
            Name = "Villa Rosa",
            IsActive = true,
            ComplianceStatus = Core.Entities.Enums.PropertyComplianceStatus.Active,
            MaxGuests = 4,
            NightlyRate = 100m,
        };
        _mockPropertyRepository.Setup(x => x.GetByIdAsync(property.Id)).ReturnsAsync(property);
        _mockOrgService.Setup(x => x.GetByIdAsync(property.OrgId)).ReturnsAsync(new OrgEntity
        {
            PlanTier = PlanTier.Pro,
            SubscriptionId = $"sub_test_{Guid.NewGuid():N}",
            SubscriptionStatus = SubscriptionStatus.Active,
            Id = property.OrgId,
            StripeConnectedAccountId = "acct_deferred",
            ConnectChargesEnabled = true,
        });
        _mockTouristTax
            .Setup(x => x.QuoteAsync(It.IsAny<TouristTaxComune>(), It.IsAny<TouristTaxStay>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TouristTaxQuote(TouristTaxQuoteStatus.RateUnavailable, null, 10, 0, false, [], []));
        _mockTouristTax
            .Setup(x => x.QuoteSwissAsync(It.IsAny<SwissPlaceLookup>(), It.IsAny<TouristTaxStay>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TouristTaxQuote(TouristTaxQuoteStatus.RateUnavailable, null, 10, 0, false, [], []));
        _mockRepository.Setup(x => x.IsAvailableAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>()))
            .ReturnsAsync(true);
        return property;
    }

    private static DirectBookingCreateInput DirectInput(
        Guid propertyId, DateTime checkIn, DateTime checkOut, PaymentOption paymentOption) => new(
        propertyId,
        checkIn,
        checkOut,
        2,
        0,
        new DirectBookingGuestInput("Ada", "Lovelace", "guest@example.com", null, "IT"),
        "2026-06-direct-checkout-v1",
        "127.0.0.1",
        null,
        paymentOption);

    private static DirectBookingCreateInput OnSiteInput(Guid propertyId, DateTime checkIn, DateTime checkOut) => new(
        propertyId,
        checkIn,
        checkOut,
        2,
        0,
        new DirectBookingGuestInput("Ada", "Lovelace", "guest@example.com", null, "IT"),
        "2026-06-direct-checkout-v1",
        "127.0.0.1",
        null,
        PaymentOption.OnSite);

    [Fact]
    public async Task CreateManualBookingAsync_WithValidBooking_StoresConfirmedManualBookingWithGuestSnapshot()
    {
        var orgId = Guid.NewGuid();
        var booking = new Booking
        {
            PropertyId = Guid.NewGuid(),
            OrgId = orgId,
            CheckInDate = TimeProvider.System.TodayInRome().AddDays(1),
            CheckOutDate = TimeProvider.System.TodayInRome().AddDays(5),
            TotalPrice = 500m,
            NumberOfGuests = 2,
            Status = BookingStatus.Pending,
            Source = BookingSource.Direct,
        };
        var guest = new Guest { FirstName = "Mario", LastName = "Rossi", Email = "mario@example.com" };
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>())).ReturnsAsync((Booking b) => b);
        _mockRepository.Setup(x => x.IsAvailableAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>()))
            .ReturnsAsync(true);
        _mockGuestRepository.Setup(x => x.AddAsync(It.IsAny<Guest>())).ReturnsAsync((Guest g) => g);

        var result = await _service.CreateManualBookingAsync(booking, guest);

        Assert.Equal(BookingStatus.Confirmed, result.Status);
        Assert.Equal(BookingSource.Manual, result.Source);
        Assert.Equal(guest.Id, result.GuestId);
        Assert.Equal(orgId, guest.OrgId);
        _mockGuestRepository.Verify(x => x.AddAsync(guest), Times.Once);
        _mockRepository.Verify(x => x.AddAsync(It.Is<Booking>(b =>
            b.Status == BookingStatus.Confirmed && b.Source == BookingSource.Manual)), Times.Once);
        _mockHoldExpiry.Verify(x => x.ExpireOverlappingHoldsAsync(
            booking.PropertyId, booking.CheckInDate, booking.CheckOutDate, It.IsAny<CancellationToken>()), Times.Once);
        _mockRepository.Verify(x => x.IsAvailableAsync(
            booking.PropertyId, booking.CheckInDate, booking.CheckOutDate, 15), Times.Once);
    }

    [Fact]
    public async Task CreateManualBookingAsync_WithPastCheckIn_ThrowsDomainRuleWithoutStoringGuest()
    {
        var booking = new Booking
        {
            PropertyId = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            CheckInDate = TimeProvider.System.TodayInRome().AddDays(-2),
            CheckOutDate = TimeProvider.System.TodayInRome().AddDays(1),
            TotalPrice = 500m,
            NumberOfGuests = 2,
        };

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() =>
            _service.CreateManualBookingAsync(booking, new Guest()));

        Assert.Equal(BookingErrorCodes.CreateInvalid, ex.Code);
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Booking>()), Times.Never);
        _mockGuestRepository.Verify(x => x.AddAsync(It.IsAny<Guest>()), Times.Never);
    }

    [Fact]
    public async Task CreateManualBookingAsync_OverlappingDates_ThrowsConflictWithoutStoringGuest()
    {
        var booking = new Booking
        {
            PropertyId = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            CheckInDate = TimeProvider.System.TodayInRome().AddDays(10),
            CheckOutDate = TimeProvider.System.TodayInRome().AddDays(14),
            TotalPrice = 500m,
            NumberOfGuests = 2,
        };
        _mockRepository.Setup(x => x.IsAvailableAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>()))
            .ReturnsAsync(false);

        var ex = await Assert.ThrowsAsync<DomainConflictException>(() =>
            _service.CreateManualBookingAsync(booking, new Guest()));

        Assert.Equal(BookingErrorCodes.DatesUnavailable, ex.Code);
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Booking>()), Times.Never);
        _mockGuestRepository.Verify(x => x.AddAsync(It.IsAny<Guest>()), Times.Never);
    }

    [Fact]
    public async Task CreateManualBookingAsync_DatesTakenConcurrently_ThrowsConflictAndRemovesGuestSnapshot()
    {
        var booking = new Booking
        {
            PropertyId = Guid.NewGuid(),
            OrgId = Guid.NewGuid(),
            CheckInDate = TimeProvider.System.TodayInRome().AddDays(10),
            CheckOutDate = TimeProvider.System.TodayInRome().AddDays(14),
            TotalPrice = 500m,
            NumberOfGuests = 2,
        };
        var guest = new Guest();
        _mockRepository.Setup(x => x.IsAvailableAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>()))
            .ReturnsAsync(true);
        _mockGuestRepository.Setup(x => x.AddAsync(It.IsAny<Guest>())).ReturnsAsync((Guest g) => g);
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>()))
            .ThrowsAsync(new InvalidOperationException("Property not available for selected dates"));

        var ex = await Assert.ThrowsAsync<DomainConflictException>(() =>
            _service.CreateManualBookingAsync(booking, guest));

        Assert.Equal(BookingErrorCodes.DatesUnavailable, ex.Code);
        _mockGuestRepository.Verify(x => x.DeleteAsync(guest.Id), Times.Once);
    }

    [Fact]
    public async Task IsPropertyAvailableAsync_WithAvailableProperty_ExpiresOverlappingHoldsFirstAndReturnsTrue()
    {
        var propertyId = Guid.NewGuid();
        var checkIn = TimeProvider.System.TodayInRome().AddDays(10);
        var checkOut = TimeProvider.System.TodayInRome().AddDays(15);
        var sequence = new List<string>();
        _mockHoldExpiry
            .Setup(x => x.ExpireOverlappingHoldsAsync(propertyId, checkIn, checkOut, It.IsAny<CancellationToken>()))
            .Callback(() => sequence.Add("expire"))
            .ReturnsAsync(CheckoutHoldExpiryRun.Empty);
        _mockRepository.Setup(x => x.IsAvailableAsync(propertyId, checkIn, checkOut, 15))
            .Callback(() => sequence.Add("availability"))
            .ReturnsAsync(true);

        var result = await _service.IsPropertyAvailableAsync(propertyId, checkIn, checkOut);

        Assert.True(result);
        Assert.Equal(["expire", "availability"], sequence);
    }

    [Fact]
    public async Task GetCalendarAsync_ReadsWithHoldTtlAndCancelsNothing()
    {
        var propertyId = Guid.NewGuid();
        var start = TimeProvider.System.TodayInRome();
        var end = start.AddDays(30);
        _mockRepository.Setup(x => x.GetByDateRangeAsync(propertyId, start, end, 15))
            .ReturnsAsync([]);

        var result = await _service.GetCalendarAsync(propertyId, start, end);

        Assert.Empty(result);
        _mockRepository.Verify(x => x.GetByDateRangeAsync(propertyId, start, end, 15), Times.Once);
        _mockHoldExpiry.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UpdateBookingAsync_WithPastUnchangedCheckIn_AllowsCheckoutStatusUpdate()
    {
        var bookingId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        var guestId = Guid.NewGuid();
        var checkIn = TimeProvider.System.TodayInRome().AddDays(-2);
        var checkOut = TimeProvider.System.TodayInRome();
        var existing = new Booking
        {
            Id = bookingId,
            PropertyId = propertyId,
            GuestId = guestId,
            CheckInDate = checkIn,
            CheckOutDate = checkOut,
            Status = BookingStatus.CheckedIn,
            TotalPrice = 500m,
            NumberOfGuests = 2,
        };
        var update = new Booking
        {
            Id = bookingId,
            PropertyId = propertyId,
            GuestId = guestId,
            CheckInDate = checkIn,
            CheckOutDate = checkOut,
            Status = BookingStatus.CheckedOut,
            TotalPrice = 500m,
            NumberOfGuests = 2,
        };

        _mockRepository.Setup(x => x.GetByIdAsync(bookingId)).ReturnsAsync(existing);
        _mockRepository.Setup(x => x.UpdateAsync(update)).ReturnsAsync(update);

        var result = await _service.UpdateBookingAsync(update);

        Assert.Equal(BookingStatus.CheckedOut, result.Status);
        _mockRepository.Verify(x => x.UpdateAsync(update), Times.Once);
    }

    [Fact]
    public async Task UpdateBookingAsync_CancelledBooking_ThrowsDomainRuleException()
    {
        var (existing, update) = CreateFutureBookingPair(BookingStatus.Cancelled);
        _mockRepository.Setup(x => x.GetByIdAsync(existing.Id)).ReturnsAsync(existing);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => _service.UpdateBookingAsync(update));

        Assert.Equal("booking_update_invalid", ex.Code);
        Assert.Equal("BookingUpdateInvalid", ex.MessageKey);
        _mockRepository.Verify(x => x.UpdateAsync(It.IsAny<Booking>()), Times.Never);
    }

    [Fact]
    public async Task UpdateBookingAsync_OverlappingBooking_ThrowsDomainConflictException()
    {
        var (existing, update) = CreateFutureBookingPair(BookingStatus.Confirmed);
        _mockRepository.Setup(x => x.GetByIdAsync(existing.Id)).ReturnsAsync(existing);
        _mockRepository
            .Setup(x => x.UpdateAsync(update))
            .ThrowsAsync(new InvalidOperationException("Property not available for selected dates"));

        var ex = await Assert.ThrowsAsync<DomainConflictException>(() => _service.UpdateBookingAsync(update));

        Assert.Equal("booking_dates_unavailable", ex.Code);
        Assert.Equal("BookingDatesUnavailable", ex.MessageKey);
    }

    [Fact]
    public async Task UpdateBookingAsync_RepositoryFailsForOtherReason_PropagatesOriginalException()
    {
        var (existing, update) = CreateFutureBookingPair(BookingStatus.Confirmed);
        _mockRepository.Setup(x => x.GetByIdAsync(existing.Id)).ReturnsAsync(existing);
        _mockRepository
            .Setup(x => x.UpdateAsync(update))
            .ThrowsAsync(new InvalidOperationException("The instance of entity type 'Booking' cannot be tracked"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpdateBookingAsync(update));
    }

    private static (Booking Existing, Booking Update) CreateFutureBookingPair(BookingStatus existingStatus)
    {
        var bookingId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        var guestId = Guid.NewGuid();
        var checkIn = TimeProvider.System.TodayInRome().AddDays(10);
        var checkOut = checkIn.AddDays(3);
        Booking Create(BookingStatus status) => new()
        {
            Id = bookingId,
            PropertyId = propertyId,
            GuestId = guestId,
            CheckInDate = checkIn,
            CheckOutDate = checkOut,
            Status = status,
            TotalPrice = 500m,
            NumberOfGuests = 2,
        };

        return (Create(existingStatus), Create(BookingStatus.Confirmed));
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_StaySupplementsOn_AddsTheChildrenOfTheirAgeBandAndThePets()
    {
        var property = PropertyWithSupplements();
        var service = NewServiceWithStaySupplements(on: true);
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var quote = await service.QuoteDirectBookingAsync(
            new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(7), 2, 2, [1, 8], Pets: true));

        Assert.Equal(70m, quote.Supplements.ChildrenTotal);
        Assert.Equal(30m, quote.Supplements.PetsTotal);
        Assert.True(quote.Supplements.ChildAgesMatter);
        Assert.Equal(800m, quote.BasePrice);
        Assert.Equal(800m, quote.TotalPrice);
        var lines = StayPricing.Lines(quote);
        Assert.Equal(
            [QuoteLineKind.Nights, QuoteLineKind.ChildrenSupplement, QuoteLineKind.PetSupplement, QuoteLineKind.Total],
            lines.Select(line => line.Kind));
        Assert.Equal(new QuoteLine(QuoteLineKind.ChildrenSupplement, 1, 1000, 7000) { FromAge = 3, ToAge = 12 }, lines[1]);
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_StaySupplementsOff_ChargesOnlyTheNights()
    {
        var property = PropertyWithSupplements();
        var service = NewServiceWithStaySupplements(on: false);
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var quote = await service.QuoteDirectBookingAsync(
            new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(7), 2, 2, [1, 8], Pets: true));

        Assert.Equal(StaySupplementsQuote.None, quote.Supplements);
        Assert.Equal(700m, quote.BasePrice);
    }

    [Fact]
    public async Task QuoteDirectBookingAsync_HouseRefusesPets_DoesNotChargeThePetFee()
    {
        var property = PropertyWithSupplements();
        property.PetsPolicy = Core.Entities.Enums.PetsPolicy.No;
        var service = NewServiceWithStaySupplements(on: true);
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var quote = await service.QuoteDirectBookingAsync(
            new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(7), 2, 0, null, Pets: true));

        Assert.Null(quote.Supplements.Pets);
        Assert.Equal(700m, quote.BasePrice);
    }

    [Fact]
    public async Task CreateDirectBookingAsync_SupplementDependsOnAgesNotGiven_IsRefusedBeforePersisting()
    {
        var property = PropertyWithSupplements();
        var service = NewServiceWithStaySupplements(on: true);
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);
        var input = DirectInput(property.Id, checkIn, checkIn.AddDays(7), PaymentOption.Immediate) with { NumberOfChildren = 1 };

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => service.CreateDirectBookingAsync(input));

        Assert.Equal(DirectBookingErrorCodes.StayChildAgesRequired, ex.Code);
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Booking>()), Times.Never);
    }

    [Theory]
    [InlineData(true, 30, 30)]
    [InlineData(true, 1, null)]
    [InlineData(false, 30, null)]
    public async Task QuoteDirectBookingAsync_OffersTheDepositOnlyWithTheFlagAndAChargeDayAhead(bool on, int daysToArrival, int? expectedPercent)
    {
        var property = ConnectReadyProperty();
        var checkIn = TimeProvider.System.TodayInRome().AddDays(daysToArrival);
        var service = NewServiceWithFlags(on ? [FeatureFlags.DirectBookingDeposit] : []);

        var quote = await service.QuoteDirectBookingAsync(new DirectBookingQuoteInput(property.Id, checkIn, checkIn.AddDays(3), 2, 0));

        Assert.Equal(expectedPercent, quote.PaymentOptions.DepositPercent);
    }

    [Fact]
    public async Task CreateDirectBookingAsync_Deposit_ChargesOnlyTheShareOnTheAccountOfTheHost()
    {
        var property = ConnectReadyProperty();
        _mockRepository.Setup(x => x.AddAsync(It.IsAny<Booking>())).ReturnsAsync((Booking b) => b);
        _mockStripe
            .Setup(x => x.CreateConnectedAccountDepositIntentAsync(
                It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(new Stripe.PaymentIntent { Id = "pi_deposit", ClientSecret = "pi_deposit_secret", CustomerId = "cus_deposit" });
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var result = await NewServiceWithFlags(FeatureFlags.DirectBookingDeposit)
            .CreateDirectBookingAsync(DirectInput(property.Id, checkIn, checkIn.AddDays(3), PaymentOption.Deposit));

        Assert.Equal("pi_deposit_secret", result.ClientSecret);
        _mockStripe.Verify(x => x.CreateConnectedAccountDepositIntentAsync(
            It.IsAny<string>(), 9_000, "eur", It.Is<Dictionary<string, string>>(m => m["kind"] == "direct-booking"), "guest@example.com", "Ada Lovelace"), Times.Once);
        _mockRepository.Verify(x => x.UpdateAsync(It.Is<Booking>(b => b.StripeCustomerId == "cus_deposit")), Times.Once);
    }

    [Fact]
    public async Task CreateDirectBookingAsync_DepositWithTheFlagOff_ThrowsBeforePersisting()
    {
        var property = ConnectReadyProperty();
        var checkIn = TimeProvider.System.TodayInRome().AddDays(30);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => NewServiceWithFlags().CreateDirectBookingAsync(
            DirectInput(property.Id, checkIn, checkIn.AddDays(3), PaymentOption.Deposit)));

        Assert.Equal(DirectBookingErrorCodes.DepositUnavailable, ex.Code);
        _mockRepository.Verify(x => x.AddAsync(It.IsAny<Booking>()), Times.Never);
    }

    private Property PropertyWithSupplements()
    {
        var property = ConnectReadyProperty();
        property.ChildRateBandsJson = ChildRateBands.Serialize(
            [new ChildRateBand(0, 2, 0m), new ChildRateBand(3, 12, 10m), new ChildRateBand(13, 17, 20m)]);
        property.PetFee = 30m;
        property.PetFeeUnit = Core.Entities.Enums.PetFeeUnit.PerStay;
        property.PetsPolicy = Core.Entities.Enums.PetsPolicy.Yes;
        return property;
    }

    private BookingService NewServiceWithStaySupplements(bool on) =>
        NewServiceWithFlags(on ? [FeatureFlags.StaySupplements] : []);

    private BookingService NewServiceWithFlags(params string[] flags)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DirectBooking:ConsentVersion"] = "2026-06-direct-checkout-v1",
            ["DirectBooking:PendingTtlMinutes"] = "15",
            ["Stripe:PublishableKey"] = "pk_test",
        }).Build();
        return new BookingService(
            _mockRepository.Object,
            _mockPropertyRepository.Object,
            _mockOrgService.Object,
            _mockGuestRepository.Object,
            _mockTouristTax.Object,
            _mockStripe.Object,
            new Mock<IPaymentRepository>().Object,
            CreatePropertyICalSyncService(_db, configuration),
            configuration,
            new Mock<ILogger<BookingService>>().Object,
            _mockHoldExpiry.Object,
            new OnSiteRequestNotifier(
                _db, _emails, EmailTestHelpers.Links(), Mock.Of<ILogger<OnSiteRequestNotifier>>()),
            _mockPricing.Object,
            NoChannelManager.Instance,
            NoDayRules.Instance,
            featureFlags: new TestFeatureFlags(flags));
    }
}
