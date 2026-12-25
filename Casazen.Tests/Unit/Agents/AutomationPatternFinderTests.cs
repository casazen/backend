using Casazen.Core.Agents;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AutomationPatternFinderTests
{
    // A Friday.
    private static readonly DateOnly Today = new(2026, 12, 18);
    private static readonly Guid House = Guid.NewGuid();
    private static readonly Guid Template = Guid.NewGuid();

    private static OperatorActionCount Action(string code, int daysAgo, string? conditions = null, string? moment = null, Guid? house = null, int times = 1) =>
        new(code, "booking", house ?? House, moment, conditions, Today.AddDays(-daysAgo), times);

    private static string With(params string[] codes) => OperatorActionConditions.Join(codes)!;

    private static string Text(Guid template) => $"{OperatorActionConditions.ChoiceTemplate}{template:N}";

    private static IReadOnlyList<AutomationPattern> Find(IEnumerable<OperatorActionCount> counts) => AutomationPatternFinder.Find([.. counts], Today, new AutomationSuggestionOptions());

    private static IEnumerable<OperatorActionCount> LateMessages(params int[] daysAgo) =>
        daysAgo.Select(days => Action(OperatorActionCodes.MessageSend, days, With(OperatorActionConditions.LateArrival, OperatorActionConditions.ChoiceByHand), "arrival-1d"));

    [Fact]
    public void Find_FiveTimesInAMonthOnThreeDays_IsAHabit()
    {
        var pattern = Assert.Single(Find(LateMessages(1, 1, 5, 9, 20)));

        Assert.Equal(OperatorActionCodes.MessageSend, pattern.ActionCode);
        Assert.Equal((5, 30, 1m, "arrival-1d"), (pattern.Count, pattern.WindowDays, pattern.Consistency, pattern.Moment));
        Assert.Equal([OperatorActionConditions.LateArrival], pattern.Situation);
        Assert.Equal(House, pattern.PropertyId);
        Assert.False(pattern.IsWeekly);
    }

    [Fact]
    public void Find_FourTimes_IsNotYetAHabit() => Assert.Empty(Find(LateMessages(1, 5, 9, 20)));

    [Fact]
    public void Find_FiveTimesInTwoDays_IsOneBusyWeekend() => Assert.Empty(Find(LateMessages(1, 1, 1, 2, 2)));

    [Fact]
    public void Find_TheFifthTimeOlderThanTheWindow_DoesNotCount() => Assert.Empty(Find(LateMessages(1, 5, 9, 20, 30)));

    [Fact]
    public void Find_TheSameChoiceInFourCasesOutOfFive_IsEnough_InThreeItIsNot()
    {
        OperatorActionCount Choice(int days, Guid template) => Action(OperatorActionCodes.MessageSend, days, With(OperatorActionConditions.LateArrival, Text(template)), "arrival-1d");
        var other = Guid.NewGuid();

        var pattern = Assert.Single(Find([Choice(1, Template), Choice(4, Template), Choice(8, Template), Choice(13, Template), Choice(17, other)]));
        Assert.Equal((0.8m, Text(Template)), (pattern.Consistency, pattern.Choice));
        Assert.Empty(Find([Choice(1, Template), Choice(4, Template), Choice(8, Template), Choice(13, other), Choice(17, other)]));
    }

    [Fact]
    public void Find_AtDifferentMomentsOfTheStay_AreDifferentThings() =>
        Assert.Empty(Find(LateMessages(1, 5, 9).Concat(LateMessages(12, 20).Select(action => action with { Moment = "arrival-week" }))));

    [Fact]
    public void Find_OrdinaryMessages_AreTheJobAndNotAHabit() =>
        Assert.Empty(Find(new[] { 1, 3, 5, 8, 12, 15 }.Select(days => Action(OperatorActionCodes.MessageSend, days, With(OperatorActionConditions.ChoiceByHand), "stay"))));

    [Fact]
    public void Find_EveryFridayForFourWeeks_IsAWeeklyJob()
    {
        var pattern = Assert.Single(Find(new[] { 0, 7, 14, 21 }.Select(days => Action(OperatorActionCodes.ServiceRequest, days, With("category.linen"), $"arrival-{days % 3}d"))));

        Assert.Equal(("fri", 4, 28), (pattern.Weekday, pattern.Count, pattern.WindowDays));
        Assert.Equal(["category.linen"], pattern.Situation);
    }

    [Theory]
    [InlineData(0, 7, 14)]
    [InlineData(0, 7, 21, 28)]
    [InlineData(14, 21, 28, 35)]
    public void Find_ThreeWeeksOrAHoleOrAHabitAlreadyOver_IsNotWeekly(params int[] daysAgo) =>
        Assert.Empty(Find(daysAgo.Select(days => Action(OperatorActionCodes.ReceiptUpload, days, With("proof.alloggiatiReceipt")))));

    [Fact]
    public void Find_EveryDay_IsNotAWeeklyJob()
    {
        var pattern = Assert.Single(Find(Enumerable.Range(0, 28).Select(days => Action(OperatorActionCodes.ReceiptUpload, days, With("proof.alloggiatiReceipt")))));

        Assert.Null(pattern.Weekday);
        Assert.Equal(28, pattern.Count);
    }

    [Fact]
    public void Find_TheSameSupplierForFourSundays_NamesTheDayOfTheWork()
    {
        var marco = $"{OperatorActionConditions.ChoiceSupplier}{Guid.NewGuid():N}";
        var pattern = Assert.Single(Find(new[] { 2, 8, 17, 23 }.Select(days => Action(OperatorActionCodes.SupplierChoose, days, With("category.cleaning", "day.sun", marco)))));

        Assert.Equal(("sun", marco, 4), (pattern.Weekday, pattern.Choice, pattern.Count));
    }

    [Fact]
    public void Find_InDifferentHouses_IsForAllOfThem() =>
        Assert.Null(Assert.Single(Find(LateMessages(1, 5, 9, 12, 20).Append(Action(OperatorActionCodes.MessageSend, 3, With(OperatorActionConditions.LateArrival, OperatorActionConditions.ChoiceByHand), "arrival-1d", Guid.NewGuid())))).PropertyId);

    [Fact]
    public void Signature_WithAnotherChoiceOrHouse_IsTheSameHabit()
    {
        var pattern = Assert.Single(Find(LateMessages(1, 5, 9, 12, 20)));

        Assert.Equal(64, pattern.Signature().Length);
        Assert.Equal(pattern.Signature(), (pattern with { Choice = Text(Template), PropertyId = null, Count = 9 }).Signature());
        Assert.NotEqual(pattern.Signature(), (pattern with { Moment = "arrival-2d" }).Signature());
        Assert.NotEqual(pattern.Signature(), (pattern with { Situation = [] }).Signature());
    }

    [Fact]
    public void IsLike_AnotherHourOfTheSameHabit_StaysRefused()
    {
        var pattern = Assert.Single(Find(LateMessages(1, 5, 9, 12, 20)));
        var refused = AutomationSuggestionDetail.FromStored(AutomationSuggestionDetail.Of(pattern).ToJson());

        Assert.True((pattern with { Moment = "arrival-3d" }).IsLike(OperatorActionCodes.MessageSend, refused));
        Assert.False((pattern with { Situation = [] }).IsLike(OperatorActionCodes.MessageSend, refused));
        Assert.False(pattern.IsLike(OperatorActionCodes.PriceChange, refused));
    }

    [Fact]
    public void Join_ATextThatIsNotACode_IsDropped()
    {
        Assert.Equal("category.cleaning day.sun", OperatorActionConditions.Join(["day.sun", "category.cleaning", null, "Marco Bianchi, via Roma"]));
        Assert.Null(OperatorActionConditions.Join(["perché no"]));
    }

    [Theory]
    [InlineData(-20, "arrival-early")]
    [InlineData(-6, "arrival-week")]
    [InlineData(-1, "arrival-1d")]
    [InlineData(0, "arrival-0d")]
    [InlineData(1, "stay")]
    [InlineData(3, "departure-0d")]
    [InlineData(4, "departure+1d")]
    [InlineData(9, "departure+week")]
    [InlineData(30, "departure+later")]
    public void OfStay_IsRelativeToTheStay(int daysFromArrival, string expected)
    {
        var arrival = new DateOnly(2026, 6, 10);
        Assert.Equal(expected, OperatorActionMoments.OfStay(arrival.AddDays(daysFromArrival), arrival, arrival.AddDays(3)));
    }

    [Fact]
    public void All_EveryActionHasItsOwnCode() => Assert.Equal(OperatorActionCatalog.All.Count, OperatorActionCatalog.All.Select(kind => kind.Code).Distinct().Count());
}
