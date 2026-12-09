using Casazen.Core.Entities;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Infrastructure.Services;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class PublicStayPlannerSwissTaxTests
{
    private static readonly DateOnly Today = new(2026, 10, 9);
    private static readonly DateOnly Arrival = new(2026, 12, 14);
    private static readonly DateTime GeneratedAt = new(2026, 10, 9, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid HouseId = Guid.NewGuid();

    private static readonly SwissTouristTaxOptions TicinoRules = new()
    {
        Rules = [new SwissTouristTaxRuleOptions { Canton = "TI", RatePerPersonPerNight = 2.00m, ValidFrom = new DateOnly(2025, 1, 1), SourceUrl = "https://example.test/ti" }],
    };

    [Fact]
    public void Search_SwissHouseWithoutCantonalQuote_NeverUsesTheRatesOfAnItalianNamesake()
    {
        var card = Single(Search(House("CH", "CHF"), [ItalianRate("Lugano", 5.00m)], swissTax: null));

        Assert.Equal(60000L, card.Price.TotalCents);
        Assert.Equal(PublicStayTaxStates.NotIncluded, card.Price.IncludesTouristTax);
    }

    [Fact]
    public void Search_SwissHouseInTicino_IncludesTheCantonalTaxInFrancs()
    {
        var ticino = new SwissPlace("5192", "Lugano", "TI", SwissPlaceSource.Stored, Ambiguous: false);

        var card = Single(Search(
            House("CH", "CHF"),
            [ItalianRate("Lugano", 5.00m)],
            (_, stay) => SwissStayTouristTax.QuoteStay(TicinoRules, ticino, stay)));

        Assert.Equal(61200L, card.Price.TotalCents);
        Assert.Equal(PublicStayTaxStates.Exact, card.Price.IncludesTouristTax);
        Assert.Equal("CHF", card.Price.Currency);
    }

    [Fact]
    public void Search_ItalianHouse_StillUsesTheRatesOfItsComune()
    {
        var card = Single(Search(House("IT", "EUR"), [ItalianRate("Lugano", 5.00m)], swissTax: (_, _) => throw new InvalidOperationException()));

        Assert.Equal(63000L, card.Price.TotalCents);
        Assert.Equal(PublicStayTaxStates.Exact, card.Price.IncludesTouristTax);
    }

    private static PublicStaysResult Search(
        PublicStayHouse house,
        IReadOnlyList<TouristTaxRate> rates,
        Func<PublicStayHouse, TouristTaxStay, TouristTaxQuote>? swissTax) =>
        PublicStayPlanner.Search(
            [house],
            new PublicStayData(
                Today,
                true,
                new Dictionary<Guid, IReadOnlySet<DateOnly>>(),
                new Dictionary<Guid, IReadOnlyDictionary<DateOnly, decimal>>(),
                rates,
                new Dictionary<Guid, PublicRatingSummary>(),
                SwissTouristTax: swissTax),
            Criteria(),
            GeneratedAt);

    private static TouristTaxRate ItalianRate(string city, decimal rate) => new()
    {
        City = city,
        RegionCode = "LOM",
        RatePerPersonPerNight = rate,
        MinimumAge = 14,
        EffectiveFrom = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    private static PublicStayHouse House(string country, string currency) => new(
        HouseId,
        "casa-lugano",
        "Casa Lugano",
        "Lugano",
        null,
        46.0m,
        8.95m,
        [],
        2,
        1,
        4,
        60,
        200m,
        0m,
        0m,
        null,
        null,
        null,
        null,
        [],
        Currency: currency,
        Country: country,
        Timezone: "Europe/Zurich");

    private static PublicStaysCriteria Criteria() => new(
        Arrival,
        Arrival.AddDays(3),
        2,
        0,
        false,
        null,
        null,
        null,
        null,
        null,
        null,
        [],
        [],
        [],
        PublicSiteSearch.Recommended,
        1,
        null,
        []);

    private static PublicStayCard Single(PublicStaysResult result) => Assert.Single(result.Items);
}
