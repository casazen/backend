using System.Collections;
using System.Globalization;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Regulatory;
using Xunit;

namespace Casazen.Tests.Unit.Regulatory;

public class ComplianceReviewTextsTests
{
    private static readonly DateOnly Today = new(2027, 1, 20);

    private static readonly CultureInfo Italian = ComplianceReviewTexts.CultureOf("it");

    private static readonly CultureInfo English = ComplianceReviewTexts.CultureOf("en");

    public static TheoryData<string> Codes() => [.. ComplianceReviewCodes.ToCheck];

    [Fact]
    public void Resources_HaveTheSameKeysInBothLanguages()
    {
        static IEnumerable<string> Keys(CultureInfo culture) =>
            ComplianceReviewTexts.Resources.GetResourceSet(culture, true, false)!.Cast<DictionaryEntry>().Select(entry => (string)entry.Key).Order(StringComparer.Ordinal);

        Assert.Equal(Keys(CultureInfo.InvariantCulture), Keys(CultureInfo.GetCultureInfo("en")));
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void Of_EveryProblemIsASentenceInBothLanguages(string code)
    {
        var problem = Problem(code, stays: 1);

        var (italian, english) = (ComplianceReviewTexts.Of(problem, Today, Italian), ComplianceReviewTexts.Of(problem, Today, English));

        Assert.NotEqual(italian, english);
        Assert.All(new[] { italian, english }, text =>
        {
            Assert.EndsWith(".", text, StringComparison.Ordinal);
            Assert.DoesNotContain("{", text, StringComparison.Ordinal);
            // The agent explains with these words: if they looked like a secret or a phone number, it would read a placeholder in their place.
            Assert.Equal(text, new AgentPromptShield().Protect(text));
        });
    }

    [Fact]
    public void Of_SaysTheTwoNumbersHowManyStaysAndTheLastDay()
    {
        var problem = Problem("count_differs", stays: 3) with { LastDay = Today.AddDays(ReviewProblem.LastDays) };

        var text = ComplianceReviewTexts.Of(problem, Today, Italian);

        Assert.Contains("del 10/01/2027 dice 4 schedine, CasaZen ne aspettava 5", text, StringComparison.Ordinal);
        Assert.Contains("altri 2 soggiorni", text, StringComparison.Ordinal);
        Assert.Contains("fino al 27/01/2027", text, StringComparison.Ordinal);
        Assert.DoesNotContain("fino al", ComplianceReviewTexts.Of(problem with { LastDay = Today.AddDays(ReviewProblem.LastDays + 1) }, Today, Italian), StringComparison.Ordinal);
    }

    // What waits is never counted as proven, and nothing says that the evening is in order.
    [Fact]
    public void Summary_KeepsWhatWaitsApart()
    {
        var review = new ComplianceReview(
            DateTime.UnixEpoch, Today, [Arrival(ComplianceReviewState.Proven), Arrival(ComplianceReviewState.Waiting), Arrival(ComplianceReviewState.Waiting)], [], [], []);

        Assert.Equal("Arrivi degli ultimi 30 giorni: 3. Con la prova: 1. Ancora in attesa: 2. Da controllare: 0. Mesi ISTAT da controllare: 0.", ComplianceReviewTexts.Summary(review, Italian));
        Assert.EndsWith("You find what to do in the open activities.", ComplianceReviewTexts.Summary(review with { Problems = [Problem("not_sent", 1)] }, English), StringComparison.Ordinal);
    }

    [Fact]
    public void Of_SomeHouses_KeepsTheirProblemsWithTheirOwnHouse()
    {
        var (here, there) = (Arrival(ComplianceReviewState.ToCheck), Arrival(ComplianceReviewState.ToCheck));
        var shared = new ReviewProblem("count_differs", there.PropertyId, Today, 5, 4, [there.BookingId, here.BookingId], Today, null);
        var istat = new ReviewProblem("istat_missing", there.PropertyId, Today, null, null, [], null, null);
        var review = new ComplianceReview(DateTime.UnixEpoch, Today, [here, there], [], [shared, istat], []);

        var problem = Assert.Single(review.Of([here.PropertyId]).Problems);

        Assert.Equal((here.PropertyId, 5, 4), (problem.PropertyId, problem.Expected, problem.Found));
        Assert.Equal([here.BookingId], problem.BookingIds);
        Assert.Same(review, review.Of(null));
        Assert.Empty(review.Of([]).Problems);
    }

    private static ReviewProblem Problem(string code, int stays) =>
        code.StartsWith("istat", StringComparison.Ordinal)
            ? new ReviewProblem(code, Guid.NewGuid(), new DateOnly(2027, 1, 1), null, null, [], null, null, IstatDays: 2)
            : new ReviewProblem(code, Guid.NewGuid(), new DateOnly(2027, 1, 10), 5, 4, [.. Enumerable.Range(0, stays).Select(_ => Guid.NewGuid())], null, null);

    private static ReviewedArrival Arrival(ComplianceReviewState state) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Today, 2, state, "matched", null, Today, null, false);
}
