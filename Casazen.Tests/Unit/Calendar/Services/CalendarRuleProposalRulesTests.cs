using Casazen.Core.Calendar.Contracts;
using Casazen.Core.Calendar.Services;
using Casazen.Core.Exceptions;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Enums;
using Casazen.Core.Pricing.Services;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Calendar.Services;

public class CalendarRuleProposalRulesTests
{
    private static readonly DateOnly Today = new(2027, 2, 10);
    private static readonly DateOnly Gap = Today.AddDays(10);
    private static readonly Guid House = Guid.NewGuid();

    [Fact]
    public void FillGaps_TwoFreeNightsBeforeTheNextStay_GetAMinimumOfTwo()
    {
        var nights = NightsOf(Request(CalendarRuleMode.FillGaps, Today, Today.AddDays(6)), Facts(3, taken: Days(Today.AddDays(2), 3)));

        var changed = nights.Where(night => night.Changes).ToList();
        Assert.Equal([Today, Today.AddDays(1)], changed.Select(night => night.Date));
        Assert.All(changed, night => Assert.Equal((3, 2, true), (night.Before.MinNights, night.After.MinNights, night.InFilledGap)));
    }

    [Fact]
    public void FillGaps_FreeNightsBetweenTwoStays_GetAMinimumAsLongAsTheGapWithOneChange()
    {
        var request = Request(CalendarRuleMode.FillGaps, Today, Gap.AddDays(20));

        var nights = NightsOf(request, Facts(4, taken: [.. Days(Gap.AddDays(-3), 3), .. Days(Gap.AddDays(3), 2)]));

        Assert.Equal(Days(Gap, 3), nights.Where(night => night.Changes).Select(night => night.Date));
        var change = Assert.Single(CalendarRuleProposalRules.ChangesOf(HouseOf(nights), request));
        Assert.Equal((Gap, Gap.AddDays(2), FieldPatch<int>.Set(3)), (change.From, change.To, change.Patch.MinNights));
        Assert.Null(change.DaysOfWeek);
    }

    [Fact]
    public void FillGaps_NightsThatAlreadyHaveTheMinimumOfTheGap_AreInTheGapAndAreNotWritten()
    {
        var request = Request(CalendarRuleMode.FillGaps, Gap, Gap.AddDays(2));
        var written = new Dictionary<DateOnly, DayRuleValues> { [Gap] = new(MinNights: 4), [Gap.AddDays(1)] = new(MinNights: 3) };

        var nights = NightsOf(request, Facts(3, written, [Gap.AddDays(-1), Gap.AddDays(3)]));

        Assert.Equal(Days(Gap, 3), nights.Where(night => night.InFilledGap).Select(night => night.Date));
        Assert.Equal(Gap, Assert.Single(nights, night => night.Changes).Date);
        var change = Assert.Single(CalendarRuleProposalRules.ChangesOf(HouseOf(nights), request));
        Assert.Equal((Gap, Gap), (change.From, change.To));
    }

    [Fact]
    public void FillGaps_FreeNightsThatCanBeBooked_AreLeftAsTheyAre()
    {
        var bookable = NightsOf(Request(CalendarRuleMode.FillGaps, Today, Gap.AddDays(20)), Facts(2, taken: [Gap.AddDays(-1), Gap.AddDays(3)]));
        var freeWeeks = NightsOf(Request(CalendarRuleMode.FillGaps, Today, Gap.AddDays(20)), Facts(5, taken: Days(Today, 3)));

        Assert.DoesNotContain(bookable, night => night.Changes || night.InFilledGap);
        Assert.DoesNotContain(freeWeeks, night => night.Changes || night.InFilledGap);
    }

    [Fact]
    public void FillGaps_AGapOutOfThePeriod_IsLeftAsItIs_AndOneThatTouchesItIsFilledWhole()
    {
        var later = Gap.AddDays(10);
        var facts = Facts(3, taken: [Gap.AddDays(-1), Gap.AddDays(2), later.AddDays(-1), later.AddDays(2)]);

        var nights = NightsOf(Request(CalendarRuleMode.FillGaps, Gap.AddDays(1), Gap.AddDays(4)), facts);

        Assert.Equal([Gap, Gap.AddDays(1)], nights.Where(night => night.Changes).Select(night => night.Date));
    }

    [Theory]
    [InlineData("closedToArrival")]
    [InlineData("closedToDeparture")]
    [InlineData("maximumStay")]
    [InlineData("bookedTooLate")]
    public void FillGaps_AGapThatAShorterMinimumWouldNotOpen_IsLeftAsItIs(string why)
    {
        var (night, rule) = why switch
        {
            "closedToArrival" => (Gap, new DayRuleValues(ClosedToArrival: true)),
            "closedToDeparture" => (Gap.AddDays(2), new DayRuleValues(ClosedToDeparture: true)),
            "maximumStay" => (Gap, new DayRuleValues(MaxNights: 1)),
            _ => (Gap, new DayRuleValues(MinAdvanceDays: 30)),
        };

        var nights = NightsOf(Request(CalendarRuleMode.FillGaps, Today, Gap.AddDays(20)), Facts(3, new() { [night] = rule }, [Gap.AddDays(-1), Gap.AddDays(2)]));

        Assert.DoesNotContain(nights, changed => changed.Changes);
    }

    [Fact]
    public void FillGaps_AGapTooFarToBeBookedToday_IsFilledForWhenItCanBe()
    {
        var written = new Dictionary<DateOnly, DayRuleValues> { [Gap] = new(MaxAdvanceDays: 5) };

        var nights = NightsOf(Request(CalendarRuleMode.FillGaps, Today, Gap.AddDays(20)), Facts(3, written, [Gap.AddDays(-1), Gap.AddDays(2)]));

        Assert.Equal([Gap, Gap.AddDays(1)], nights.Where(night => night.Changes).Select(night => night.Date));
    }

    [Fact]
    public void FillGaps_ANightClosedToSale_ClosesAGapAsAStayDoes()
    {
        var written = new Dictionary<DateOnly, DayRuleValues> { [Gap.AddDays(2)] = new(ClosedToSale: true) };

        var nights = NightsOf(Request(CalendarRuleMode.FillGaps, Today, Gap.AddDays(20)), Facts(3, written, [Gap.AddDays(-1)]));

        Assert.Equal([Gap, Gap.AddDays(1)], nights.Where(night => night.Changes).Select(night => night.Date));
    }

    [Fact]
    public void MinNights_ChangesOnlyTheDaysAsked_WithOneChange()
    {
        var monday = new DateOnly(2027, 7, 5);
        var request = Request(CalendarRuleMode.MinNights, monday, monday.AddDays(13)) with { MinNights = 2, DaysOfWeek = new HashSet<DayOfWeek> { DayOfWeek.Friday, DayOfWeek.Saturday } };

        var nights = NightsOf(request, Facts(null));

        Assert.Equal(4, nights.Count);
        Assert.All(nights, night => Assert.Equal((1, 2, false), (night.Before.MinNights, night.After.MinNights, night.InFilledGap)));
        var change = Assert.Single(CalendarRuleProposalRules.ChangesOf(HouseOf(nights), request));
        Assert.Equal((monday.AddDays(4), monday.AddDays(12), FieldPatch<int>.Set(2)), (change.From, change.To, change.Patch.MinNights));
        Assert.Equal([DayOfWeek.Friday, DayOfWeek.Saturday], change.DaysOfWeek!.Order());
    }

    [Fact]
    public void MinNights_NightsAlreadyRightAndPastNights_AreNotWritten()
    {
        var request = Request(CalendarRuleMode.MinNights, Today.AddDays(-2), Today.AddDays(9)) with { MinNights = 2 };
        var written = new Dictionary<DateOnly, DayRuleValues> { [Today.AddDays(2)] = new(MinNights: 2) };

        var nights = NightsOf(request, Facts(1, written));

        Assert.Equal(Days(Today, 10), nights.Select(night => night.Date));
        Assert.Equal(
            [(Today, Today.AddDays(1)), (Today.AddDays(3), Today.AddDays(9))],
            CalendarRuleProposalRules.ChangesOf(HouseOf(nights), request).Select(change => (change.From, change.To)));
        Assert.Empty(CalendarRuleProposalRules.NightsOf(Request(CalendarRuleMode.MinNights, Today.AddDays(-9), Today.AddDays(-1)) with { MinNights = 2 }, Today, Facts(1)));
    }

    [Fact]
    public void MinNights_LongerThanTheMaximumOfANight_IsRefused()
    {
        var request = Request(CalendarRuleMode.MinNights, Today, Today.AddDays(2)) with { MinNights = 3 };
        var written = new Dictionary<DateOnly, DayRuleValues> { [Today.AddDays(1)] = new(MaxNights: 2) };

        var refusal = Assert.Throws<DomainRuleException>(() => NightsOf(request, Facts(1, written)));

        Assert.Equal(DayRuleErrorCodes.InvalidStay, refusal.Code);
    }

    [Fact]
    public void HouseMinNights_ErasesTheOneWrittenOnTheCalendar()
    {
        var request = Request(CalendarRuleMode.HouseMinNights, Today, Today.AddDays(2));
        var written = new Dictionary<DateOnly, DayRuleValues> { [Today.AddDays(1)] = new(Price: 120m, MinNights: 5) };

        var nights = NightsOf(request, Facts(2, written));

        Assert.Equal([(2, 2), (5, 2), (2, 2)], nights.Select(night => (night.Before.MinNights, night.After.MinNights)));
        var change = Assert.Single(CalendarRuleProposalRules.ChangesOf(HouseOf(nights), request));
        Assert.Equal((Today.AddDays(1), Today.AddDays(1), FieldPatch<int>.Clear, FieldPatchKind.Keep), (change.From, change.To, change.Patch.MinNights, change.Patch.Price.Kind));
    }

    [Theory]
    [InlineData(CalendarRuleMode.CloseArrivals, false, true)]
    [InlineData(CalendarRuleMode.OpenArrivals, true, false)]
    [InlineData(CalendarRuleMode.CloseDepartures, false, true)]
    [InlineData(CalendarRuleMode.OpenDepartures, true, false)]
    public void ArrivalsAndDepartures_AreClosedBySettingAndOpenedByErasing(CalendarRuleMode mode, bool closedBefore, bool closedAfter)
    {
        var arrivals = mode is CalendarRuleMode.CloseArrivals or CalendarRuleMode.OpenArrivals;
        var request = Request(mode, Today, Today);
        var written = new Dictionary<DateOnly, DayRuleValues> { [Today] = new(ClosedToArrival: arrivals && closedBefore, ClosedToDeparture: !arrivals && closedBefore) };

        var night = Assert.Single(NightsOf(request, Facts(1, written)));

        Assert.Equal((closedBefore, closedAfter), arrivals ? (night.Before.ArrivalsClosed, night.After.ArrivalsClosed) : (night.Before.DeparturesClosed, night.After.DeparturesClosed));
        var patch = Assert.Single(CalendarRuleProposalRules.ChangesOf(HouseOf([night]), request)).Patch;
        var expected = closedAfter ? FieldPatch<bool>.Set(true) : FieldPatch<bool>.Clear;
        Assert.Equal(arrivals ? (expected, FieldPatch<bool>.Keep) : (FieldPatch<bool>.Keep, expected), (patch.ClosedToArrival, patch.ClosedToDeparture));
    }

    [Fact]
    public void Mark_SaysWhenTheNightsAreAlreadyAsTheProposalWantedThem()
    {
        var request = Request(CalendarRuleMode.FillGaps, Today, Today.AddDays(6));
        var taken = Days(Today.AddDays(2), 3);
        var before = HouseOf(NightsOf(request, Facts(3, taken: taken)));
        var written = Days(Today, 2).ToDictionary(night => night, _ => new DayRuleValues(MinNights: 2));
        var after = HouseOf(NightsOf(request, Facts(3, written, taken)));

        var (seen, now) = (CalendarRuleProposalRules.MarkOf([before]), CalendarRuleProposalRules.MarkOf([after]));

        Assert.Equal(0, after.Nights.Count(night => night.Changes));
        Assert.True(now.IsWhatWasWanted(seen.ToString()));
        Assert.False(seen.IsWhatWasWanted(seen.ToString()));
    }

    [Theory]
    [InlineData(1, 2, RevenueHold.Limited)]
    [InlineData(3, 3, RevenueHold.None)]
    [InlineData(9, 5, RevenueHold.Limited)]
    public void Strategy_HoldsTheMinimumStayAsked_AndWritesTheOneHeld(int asked, int expected, RevenueHold hold)
    {
        var request = Request(CalendarRuleMode.MinNights, Gap, Gap.AddDays(1)) with { MinNights = asked };

        var nights = NightsOf(request, Facts(4) with { Limits = Between(2, 5) });

        Assert.All(nights, night => Assert.Equal((expected, hold), (night.After.MinNights, night.Hold)));
        Assert.Equal(FieldPatch<int>.Set(expected), Assert.Single(CalendarRuleProposalRules.ChangesOf(HouseOf(nights), request)).Patch.MinNights);
    }

    [Fact]
    public void Strategy_AMinimumAlreadyPastTheLimit_StaysAsItIs_WithoutARuleOfItsOwn()
    {
        var request = Request(CalendarRuleMode.MinNights, Gap, Gap.AddDays(1)) with { MinNights = 7 };

        var nights = NightsOf(request, Facts(5) with { Limits = Between(null, 3) });

        Assert.All(nights, night => Assert.Equal((5, false, RevenueHold.Limited), (night.After.MinNights, night.Changes, night.Hold)));
        Assert.Empty(CalendarRuleProposalRules.ChangesOf(HouseOf(nights), request));
    }

    [Fact]
    public void Strategy_AGapShorterThanTheMinimumItAllows_IsLeftAsItIs()
    {
        var nights = NightsOf(Request(CalendarRuleMode.FillGaps, Today, Today.AddDays(6)), Facts(4, taken: Days(Today.AddDays(2), 3)) with { Limits = Between(3, null) });

        Assert.DoesNotContain(nights, night => night.Changes || night.InFilledGap);
        Assert.Equal(Days(Today, 2), nights.Where(night => night.Hold == RevenueHold.LeftOut).Select(night => night.Date));
    }

    [Fact]
    public void Strategy_AGapLongerThanTheMinimumItAllows_GetsTheLargestOne()
    {
        var nights = NightsOf(Request(CalendarRuleMode.FillGaps, Today, Today.AddDays(6)), Facts(6, taken: Days(Today.AddDays(4), 3)) with { Limits = Between(null, 3) });

        Assert.Equal(Days(Today, 4), nights.Where(night => night.Changes).Select(night => night.Date));
        Assert.All(nights.Where(night => night.Changes), night => Assert.Equal((3, RevenueHold.Limited), (night.After.MinNights, night.Hold)));
    }

    private static RevenueLimits Between(int? atLeast, int? atMost) => new(new RevenueStrategyValues(MinNightsAtLeast: atLeast, MinNightsAtMost: atMost), [], []);

    private static IReadOnlyList<CalendarRuleNight> NightsOf(CalendarRuleRequest request, CalendarRuleFacts facts) => CalendarRuleProposalRules.NightsOf(request, Today, facts);

    private static CalendarRuleRequest Request(CalendarRuleMode mode, DateOnly from, DateOnly to) => new([House], from, to, mode);

    private static CalendarRuleFacts Facts(int? houseMinimum, Dictionary<DateOnly, DayRuleValues>? written = null, IEnumerable<DateOnly>? taken = null) =>
        new(houseMinimum, written ?? [], (taken ?? []).ToHashSet());

    private static CalendarRuleHouse HouseOf(IReadOnlyList<CalendarRuleNight> nights) => new(House, "Casa TEST", nights, CalendarChannelReach.None);

    private static List<DateOnly> Days(DateOnly from, int count) => [.. Enumerable.Range(0, count).Select(from.AddDays)];
}
