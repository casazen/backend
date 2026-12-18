using Casazen.Core.Bookings.Services;
using Xunit;

namespace Casazen.Tests.Unit.Bookings.Services;

public class BookingExternalCodesTests
{
    [Fact]
    public void Of_ChannelCode_IsTheCode() => Assert.Equal("HMABC123", BookingExternalCodes.Of(" HMABC123 ", null, "999"));

    [Fact]
    public void Of_IcalUid_IsNotACode() => Assert.Null(BookingExternalCodes.Of("uid@airbnb.com", Guid.NewGuid()));

    [Fact]
    public void Of_NoChannelCode_FallsBackToTheChannelManagerId() => Assert.Equal("OCT-1", BookingExternalCodes.Of("", null, "OCT-1"));

    [Fact]
    public void Of_DirectBooking_Null() => Assert.Null(BookingExternalCodes.Of(string.Empty, null, null));
}
