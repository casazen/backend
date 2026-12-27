using Casazen.Core.Calendar.Services;
using Xunit;

namespace Casazen.Tests.Unit.Calendar.Services;

public class FreeStretchRulesTests
{
    private static readonly DateOnly Today = new(2027, 2, 10);

    [Theory]
    [InlineData(3, true)]
    [InlineData(2, false)]
    public void Of_FreeNightsBetweenTwoStays_AreTooShortOnlyWhenNoArrivalFitsItsMinimum(int minimum, bool tooShort)
    {
        var first = Today.AddDays(10);

        var gap = Assert.Single(FreeStretchRules.Of(Nights(first, "TFFT", minimum), Today));

        Assert.Equal((first.AddDays(1), first.AddDays(2), 2, true, tooShort), (gap.From, gap.To, gap.Nights, gap.IsGap, gap.TooShort));
    }

    [Fact]
    public void Of_FreeNightsFromTodayToTheNextStay_AreClosedByTime()
    {
        var gap = Assert.Single(FreeStretchRules.Of(Nights(Today, "FFT", 3), Today));

        Assert.Equal((Today, Today.AddDays(1), true, true), (gap.From, gap.To, gap.IsGap, gap.TooShort));
    }

    [Fact]
    public void Of_FreeNightsAtTheStartOfWhatWasReadAfterToday_MayHaveBegunBefore()
    {
        var gap = Assert.Single(FreeStretchRules.Of(Nights(Today.AddDays(40), "FFT", 3), Today));

        Assert.False(gap.IsGap || gap.TooShort);
    }

    [Fact]
    public void Of_FreeNightsUpToTheEndOfWhatWasRead_MayGoOn()
    {
        var stretches = FreeStretchRules.Of(Nights(Today, "FTFF", 3), Today);

        Assert.Equal([(true, true), (false, false)], stretches.Select(stretch => (stretch.IsGap, stretch.TooShort)));
    }

    [Fact]
    public void Of_ALaterArrivalWithAShorterMinimum_MakesTheGapBookable()
    {
        var first = Today.AddDays(5);
        StretchNight[] bookable = [new(first, false, 1), new(first.AddDays(1), true, 4), new(first.AddDays(2), true, 2), new(first.AddDays(3), true, 2), new(first.AddDays(4), false, 1)];
        StretchNight[] closed = [.. bookable.Select((night, index) => index == 2 ? night with { MinNights = 3 } : night)];

        Assert.False(Assert.Single(FreeStretchRules.Of(bookable, Today)).TooShort);
        Assert.True(Assert.Single(FreeStretchRules.Of(closed, Today)).TooShort);
    }

    [Fact]
    public void Of_NothingFree_HasNoStretch()
    {
        Assert.Empty(FreeStretchRules.Of(Nights(Today, "TTT", 1), Today));
        Assert.Empty(FreeStretchRules.Of([], Today));
    }

    [Fact]
    public void Around_ReadsThirtyNightsOnBothSidesAndNeverBeforeToday()
    {
        Assert.Equal((Today, Today.AddDays(37)), FreeStretchRules.Around(Today.AddDays(-3), Today.AddDays(7), Today));
        Assert.Equal((Today, Today.AddDays(50)), FreeStretchRules.Around(Today.AddDays(12), Today.AddDays(20), Today));
        Assert.Equal((Today.AddDays(30), Today.AddDays(100)), FreeStretchRules.Around(Today.AddDays(60), Today.AddDays(70), Today));
    }

    private static StretchNight[] Nights(DateOnly first, string shape, int minimum) => [.. shape.Select((night, index) => new StretchNight(first.AddDays(index), night == 'F', minimum))];
}
