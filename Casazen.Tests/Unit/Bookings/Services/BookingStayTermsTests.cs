using Casazen.Core.Bookings.Services;
using Casazen.Core.Services;
using Casazen.Tests.Unit.Services;
using Xunit;

namespace Casazen.Tests.Unit.Bookings.Services;

public class BookingStayTermsTests
{
    private static readonly DateTime CheckIn = new(2026, 8, 10, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("2026-08-01", BookingRefundStatus.FullRefund)]
    [InlineData("2026-08-04", BookingRefundStatus.FullRefund)]
    [InlineData("2026-08-05", BookingRefundStatus.PartialRefund)]
    [InlineData("2026-08-09", BookingRefundStatus.PartialRefund)]
    [InlineData("2026-08-10", BookingRefundStatus.NoRefund)]
    public void Of_IntermediatePolicy_StatusFollowsTheGuestAreaWindows(string today, BookingRefundStatus expected)
    {
        var policy = CatalogPolicies.Get(CatalogPolicies.Intermedia);

        var terms = BookingCancellationTerms.Of(policy, policy, CheckIn, DateOnly.Parse(today), channelBooking: false)!;

        Assert.Equal(expected, terms.Status);
        Assert.Equal(new DateOnly(2026, 8, 4), terms.FullRefundUntil);
        Assert.Equal(50m, terms.PartialRefundPercent);
        Assert.Equal(new DateOnly(2026, 8, 9), terms.PartialRefundUntil);
        Assert.Equal(new DateOnly(2026, 8, 10), terms.NoRefundFrom);
        Assert.False(terms.Customized);
        Assert.Equal("Intermedia", terms.Name);
    }

    [Fact]
    public void Of_NonRefundablePolicy_HasNoWindowAndNoFirstNonRefundableDay()
    {
        var policy = CatalogPolicies.Get(CatalogPolicies.NonRimborsabile);

        var terms = BookingCancellationTerms.Of(policy, policy, CheckIn, new DateOnly(2026, 6, 1), channelBooking: false)!;

        Assert.Equal(BookingRefundStatus.NoRefund, terms.Status);
        Assert.Null(terms.FullRefundUntil);
        Assert.Null(terms.PartialRefundUntil);
        Assert.Null(terms.NoRefundFrom);
    }

    [Fact]
    public void Of_HostOverride_IsMarkedCustomizedAndChannelTermsAreFlagged()
    {
        var catalog = CatalogPolicies.Get(CatalogPolicies.Ampia);
        var effective = CatalogPolicies.Get(CatalogPolicies.Ampia);
        effective.FullRefundHours = 48;

        var terms = BookingCancellationTerms.Of(catalog, effective, CheckIn, new DateOnly(2026, 8, 1), channelBooking: true)!;

        Assert.True(terms.Customized);
        Assert.True(terms.ChannelTermsApply);
        Assert.Equal(new DateOnly(2026, 8, 7), terms.FullRefundUntil);
    }

    [Fact]
    public void Of_PropertyWithoutPolicy_ReturnsNull()
    {
        Assert.Null(BookingCancellationTerms.Of(null, null, CheckIn, new DateOnly(2026, 8, 1), channelBooking: false));
    }

    [Theory]
    [InlineData("de", "IT", "de", GuestLanguageSource.CheckIn)]
    [InlineData(null, "DE", "de", GuestLanguageSource.Country)]
    [InlineData("xx", "FR", "fr", GuestLanguageSource.Country)]
    public void GuestLanguage_CheckInChoiceWinsOverTheCountry(string? checkIn, string country, string language, GuestLanguageSource source)
    {
        var result = BookingGuestLanguage.Of(checkIn, country);

        Assert.Equal(new BookingGuestLanguage(language, source), result);
    }

    [Fact]
    public void GuestLanguage_NeitherChoiceNorCountry_IsUnknown()
    {
        Assert.Null(BookingGuestLanguage.Of(null, null));
    }
}
