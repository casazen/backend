using Casazen.Core.Dashboard.Reports;
using Xunit;

namespace Casazen.Tests.Unit.Dashboard.Reports;

public class ReportGuestRulesTests
{
    private static readonly Guid Ulivo = Guid.NewGuid();
    private static readonly Guid Darsena = Guid.NewGuid();
    private static readonly Dictionary<Guid, string> Properties = new() { [Ulivo] = "Villa Ulivo", [Darsena] = "Darsena Due" };
    private static readonly DateTime Start = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);

    private static ReportRating Rating(Guid property, decimal rating, decimal? cleanliness = null) =>
        new(property, new DateOnly(2026, 5, 1), rating, cleanliness is { } value ? [new ReportCategoryRating("Cleanliness", value)] : []);

    private static ReportThreadMessage Message(Guid thread, int minute, ReportMessageAuthor author) => new(thread, Start.AddMinutes(minute), author);

    [Fact]
    public void ReplyMinutes_AutomaticAnswerInBetween_DoesNotStopTheClock()
    {
        var thread = Guid.NewGuid();
        var minutes = ReportGuestRules.ReplyMinutes(
            [
                Message(thread, 0, ReportMessageAuthor.Guest),
                Message(thread, 1, ReportMessageAuthor.Automatic),
                Message(thread, 10, ReportMessageAuthor.Guest),
                Message(thread, 30, ReportMessageAuthor.Person),
                Message(thread, 31, ReportMessageAuthor.Person),
                Message(thread, 60, ReportMessageAuthor.Guest),
            ],
            Start,
            Start.AddDays(1));

        Assert.Equal([30d], minutes);
    }

    [Fact]
    public void MedianReplyMinutes_EvenCount_TakesTheMiddle()
    {
        Assert.Equal(18, ReportGuestRules.MedianReplyMinutes([5, 16, 20, 900]));
        Assert.Null(ReportGuestRules.MedianReplyMinutes([]));
    }

    // 100 people: Germany 50, Italy 38, France 6, three from Malta and three from Peru. The last two would point at a family.
    [Fact]
    public void OriginsOf_SmallCountries_GoToTheOthers()
    {
        var shares = ReportGuestRules.OriginsOf(new Dictionary<string, int> { ["DE"] = 50, ["IT"] = 38, ["FR"] = 6, ["MT"] = 3, ["PE"] = 3 });

        Assert.Equal([("DE", 0.50m), ("IT", 0.38m), ("FR", 0.06m), (null, 0.06m)], shares.Select(s => (s.CountryCode, s.Share)));
    }

    [Fact]
    public void OriginsOf_OthersTooFew_TakeInTheSmallestCountryShown()
    {
        var shares = ReportGuestRules.OriginsOf(new Dictionary<string, int> { ["DE"] = 12, ["FR"] = 6, ["MT"] = 2 });

        Assert.Equal([("DE", 0.60m), (null, 0.40m)], shares.Select(s => (s.CountryCode, s.Share)));
    }

    [Fact]
    public void OriginsOf_FewPeople_ShowsNothing()
    {
        Assert.Empty(ReportGuestRules.OriginsOf(new Dictionary<string, int> { ["DE"] = 4 }));
        Assert.Null(Assert.Single(ReportGuestRules.OriginsOf(new Dictionary<string, int> { ["DE"] = 3, ["IT"] = 3 })).CountryCode);
    }

    [Fact]
    public void ReturningRate_GuestsWithTwoStays_AreTheOnesWhoCameBack()
    {
        Assert.Equal(0.25m, ReportGuestRules.ReturningRate([new("a", 1), new("b", 3), new("c", 1), new("d", 1)]));
        Assert.Null(ReportGuestRules.ReturningRate([]));
    }

    [Fact]
    public void ByCategory_OneVoteOnly_NamesNoHouse()
    {
        ReportRating[] ratings =
        [
            Rating(Ulivo, 5m, 5m), Rating(Ulivo, 5m, 5m), Rating(Ulivo, 5m, 4.8m),
            Rating(Darsena, 4m, 4m), Rating(Darsena, 4m, 4.2m), Rating(Darsena, 4m, 4.1m),
        ];
        var row = Assert.Single(ReportGuestRules.ByCategory(ratings, [Rating(Ulivo, 4m, 4.4m)], Properties));

        Assert.Equal(new ReportCategoryRow("cleanliness", 4.5m, 4.4m, 6, "Villa Ulivo", "Darsena Due"), row);
        Assert.Null(Assert.Single(ReportGuestRules.ByCategory([ratings[0], ratings[3]], [], Properties)).BestProperty);
    }

    [Fact]
    public void ByCategory_ChannelWithoutCategories_IsEmpty() => Assert.Empty(ReportGuestRules.ByCategory([Rating(Ulivo, 5m)], [], Properties));

    [Fact]
    public void RatingsPeriodOf_PeriodStillRunning_EndsToday() =>
        Assert.Equal(
            new ReportPeriod(new DateOnly(2025, 12, 19), new DateOnly(2026, 12, 18)),
            ReportGuestRules.RatingsPeriodOf(new ReportPeriod(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31)), new DateOnly(2026, 12, 18)));
}
