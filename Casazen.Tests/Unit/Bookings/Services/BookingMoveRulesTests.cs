using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;
using Xunit;

namespace Casazen.Tests.Unit.Bookings.Services;

public class BookingMoveRulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 18);
    private static readonly Guid From = Guid.NewGuid();
    private static readonly Guid To = Guid.NewGuid();

    private static BookingMoveFacts Stay(
        BookingStatus status = BookingStatus.Confirmed, int arrivalInDays = 5, BookingSource source = BookingSource.Manual,
        string? octorateId = null, Guid? feedId = null, int guests = 2, bool reported = false, bool mirrored = false, DateTime? noShowAt = null) =>
        new(From, status, noShowAt, Today.AddDays(arrivalInDays), source, octorateId, feedId, guests, "EUR", reported, mirrored);

    private static BookingMoveTarget Unit(bool active = true, bool shortRent = true, string currency = "EUR", int maxGuests = 4) =>
        new(To, active, shortRent, currency, maxGuests);

    [Fact]
    public void Refusal_AConfirmedFutureStayOfTheHost_ToAFreeUnit_IsAllowed()
    {
        Assert.Null(BookingMoveRules.Refusal(Stay(), Unit(), Today));
        Assert.Null(BookingMoveRules.Refusal(Stay(arrivalInDays: 0), Unit(currency: "eur"), Today));
        Assert.Null(BookingMoveRules.Refusal(Stay(guests: 9), Unit(maxGuests: 0), Today));
    }

    [Fact]
    public void Refusal_TheSameUnit_IsRefused()
    {
        Assert.Equal(BookingMoveErrors.SameProperty, BookingMoveRules.Refusal(Stay(), Unit() with { PropertyId = From }, Today));
    }

    [Theory]
    [InlineData(BookingStatus.Pending, 5, false)]
    [InlineData(BookingStatus.Cancelled, 5, false)]
    [InlineData(BookingStatus.Confirmed, -1, false)]
    [InlineData(BookingStatus.Confirmed, 5, true)]
    public void Refusal_AStayThatIsNotConfirmedStartedOrANoShow_CannotMove(BookingStatus status, int arrivalInDays, bool noShow)
    {
        var stay = Stay(status, arrivalInDays, noShowAt: noShow ? new DateTime(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc) : null);

        Assert.Equal(BookingMoveErrors.NotMovable, BookingMoveRules.Refusal(stay, Unit(), Today));
    }

    public static TheoryData<BookingMoveFacts> HeldOutside => new()
    {
        Stay(source: BookingSource.Airbnb),
        Stay(source: BookingSource.BookingCom),
        Stay(octorateId: "TEST-OCT-1"),
        Stay(feedId: Guid.NewGuid()),
        Stay(mirrored: true),
    };

    [Theory]
    [MemberData(nameof(HeldOutside))]
    public void Refusal_AStayAChannelOrAFeedHolds_StaysWhereTheChannelPutIt(BookingMoveFacts stay)
    {
        Assert.True(BookingMoveRules.IsHeldOutside(stay));
        Assert.Equal(BookingMoveErrors.OnChannel, BookingMoveRules.Refusal(stay, Unit(), Today));
    }

    [Fact]
    public void Refusal_AStayAlreadyReportedToThePolice_CannotMove()
    {
        Assert.Equal(BookingMoveErrors.AlreadyReported, BookingMoveRules.Refusal(Stay(reported: true), Unit(), Today));
    }

    [Fact]
    public void Refusal_TheUnitMustBeActiveShortRentInTheSameCurrencyAndBigEnough()
    {
        Assert.Equal(BookingMoveErrors.TargetInactive, BookingMoveRules.Refusal(Stay(), Unit(active: false), Today));
        Assert.Equal(BookingMoveErrors.TargetInactive, BookingMoveRules.Refusal(Stay(), Unit(shortRent: false), Today));
        Assert.Equal(BookingMoveErrors.CurrencyMismatch, BookingMoveRules.Refusal(Stay(), Unit(currency: "CHF"), Today));
        Assert.Equal(BookingMoveErrors.CapacityExceeded, BookingMoveRules.Refusal(Stay(guests: 5), Unit(maxGuests: 4), Today));
    }

    [Fact]
    public void BookingRefusal_LooksAtTheStayOnly()
    {
        Assert.Null(BookingMoveRules.BookingRefusal(Stay(), Today));
        Assert.Equal(BookingMoveErrors.OnChannel, BookingMoveRules.BookingRefusal(Stay(source: BookingSource.Airbnb), Today));
    }
}
