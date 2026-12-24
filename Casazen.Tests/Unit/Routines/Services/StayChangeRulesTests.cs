using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Routines.Services;
using Xunit;

namespace Casazen.Tests.Unit.Routines.Services;

public class StayChangeRulesTests
{
    private static GuestStayChange Change(int arrivalBy = 0, int departureBy = 0, int adults = 2, decimal total = 300m) => new()
    {
        OriginalArrival = new DateTime(2027, 5, 10),
        OriginalDeparture = new DateTime(2027, 5, 13),
        OriginalGuests = 2,
        Arrival = new DateTime(2027, 5, 10).AddDays(arrivalBy),
        Departure = new DateTime(2027, 5, 13).AddDays(departureBy),
        Adults = adults,
        OriginalTotal = 300m,
        ProposedTotal = total,
    };

    private static StayChangeLimits? Read(string config)
    {
        Assert.True(RoutineAction.TryParse(System.Text.Json.JsonDocument.Parse($$"""{"type":"ApplyStayChange","config":{{config}}}""").RootElement, out var action));
        Assert.Equal(StayChangeRules.Read(action) is not null, Casazen.Core.Services.RoutineActionRules.IsValidConfig(action));
        return StayChangeRules.Read(action);
    }

    [Theory]
    [InlineData(0, 1, 2, StayChangeKind.Extend)]
    [InlineData(-1, 0, 2, StayChangeKind.Extend)]
    [InlineData(0, -1, 2, StayChangeKind.Shorten)]
    [InlineData(1, 1, 2, StayChangeKind.Move)]
    [InlineData(1, 3, 2, StayChangeKind.Move)]
    [InlineData(0, 0, 3, StayChangeKind.Guests)]
    public void KindsOf_NamesWhatTheGuestAsks(int arrivalBy, int departureBy, int adults, StayChangeKind kind) =>
        Assert.Equal([kind], StayChangeRules.KindsOf(Change(arrivalBy, departureBy, adults)));

    [Fact]
    public void Allows_NeedsEveryKindAndEveryLimit()
    {
        var extend = Read("""{"kinds":["Extend"],"maxExtraNights":2}""")!;
        Assert.True(StayChangeRules.Allows(extend, Change(departureBy: 2, total: 500m)));
        Assert.False(StayChangeRules.Allows(extend, Change(departureBy: 3, total: 600m)));
        Assert.False(StayChangeRules.Allows(extend, Change(departureBy: 1, adults: 3, total: 450m)));
        Assert.False(StayChangeRules.Allows(extend, Change(departureBy: 1, total: 299m)));

        Assert.False(StayChangeRules.Allows(Read("""{"kinds":["Shorten"]}""")!, Change(departureBy: -1, total: 200m)));
        var refunds = Read("""{"kinds":["Shorten"],"maxPriceDrop":100}""")!;
        Assert.True(StayChangeRules.Allows(refunds, Change(departureBy: -1, total: 200m)));
        Assert.False(StayChangeRules.Allows(refunds, Change(departureBy: -1, total: 199.99m)));
    }

    [Theory]
    [InlineData(BookingSource.Direct, BookingStatus.Confirmed, 0, true)]
    [InlineData(BookingSource.Direct, BookingStatus.Confirmed, -1, false)]
    [InlineData(BookingSource.Direct, BookingStatus.CheckedIn, 0, false)]
    [InlineData(BookingSource.Airbnb, BookingStatus.Confirmed, 3, false)]
    public void IsOpen_OnlyAConfirmedDirectStayThatHasNotStarted(BookingSource source, BookingStatus status, int arrivalIn, bool open)
    {
        var today = new DateTime(2027, 5, 10);
        Assert.Equal(open, StayChangeRules.IsOpen(new Booking { Source = source, Status = status, CheckInDate = today.AddDays(arrivalIn) }, today));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"kinds":[]}""")]
    [InlineData("""{"kinds":["Cancel"]}""")]
    [InlineData("""{"kinds":["Extend"],"maxExtraNights":0}""")]
    [InlineData("""{"kinds":["Shorten"],"maxPriceDrop":"tutto"}""")]
    public void Read_ALimitThatIsNotReadable_RefusesTheStep(string config) => Assert.Null(Read(config));
}
