using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class StaySupplementsTests
{
    private static readonly IReadOnlyList<ChildRateBand> ThreeBands =
        [new ChildRateBand(0, 2, 0m), new ChildRateBand(3, 12, 10m), new ChildRateBand(13, 17, 20m)];

    [Fact]
    public void Quote_AgeBands_ChargesEachChildTheAmountOfItsBand()
    {
        var quote = StaySupplements.Quote(ThreeBands, null, null, nights: 7, children: 3, childrenAges: [1, 8, 17], pets: false);

        Assert.True(quote.ChildAgesMatter);
        Assert.False(quote.ChildAgesRequired);
        Assert.Equal(
            [new ChildSupplementLine(3, 12, 1, 7, 10m), new ChildSupplementLine(13, 17, 1, 7, 20m)],
            quote.Children);
        Assert.Equal(210m, quote.ChildrenTotal);
        Assert.Null(quote.Pets);
        Assert.Equal(210m, quote.Total);
    }

    [Fact]
    public void Quote_ChildYoungerThanEveryPayingBand_PaysNothing()
    {
        var quote = StaySupplements.Quote(ThreeBands, null, null, nights: 7, children: 1, childrenAges: [1], pets: false);

        Assert.Empty(quote.Children);
        Assert.Equal(0m, quote.Total);
        Assert.False(quote.ChildAgesRequired);
    }

    [Fact]
    public void Quote_AgesMissingWhenTheyMatter_RequiresThemAndPricesNoChild()
    {
        var quote = StaySupplements.Quote(ThreeBands, 30m, PetFeeUnit.PerStay, nights: 7, children: 2, childrenAges: [8], pets: true);

        Assert.True(quote.ChildAgesRequired);
        Assert.Empty(quote.Children);
        Assert.Equal(30m, quote.Total);
    }

    [Fact]
    public void Quote_SameAmountForEveryAge_NeedsNoAges()
    {
        IReadOnlyList<ChildRateBand> flat = [new ChildRateBand(0, 17, 15m)];

        var quote = StaySupplements.Quote(flat, null, null, nights: 4, children: 2, childrenAges: null, pets: false);

        Assert.False(quote.ChildAgesMatter);
        Assert.False(quote.ChildAgesRequired);
        Assert.Equal([new ChildSupplementLine(0, 17, 2, 4, 15m)], quote.Children);
        Assert.Equal(120m, quote.Total);
    }

    [Fact]
    public void Quote_NoBandsOrOnlyFreeBands_ChargesNoChildAndAsksNoAge()
    {
        var none = StaySupplements.Quote([], null, null, nights: 3, children: 2, childrenAges: null, pets: false);
        var free = StaySupplements.Quote([new ChildRateBand(0, 17, 0m)], null, null, nights: 3, children: 2, childrenAges: null, pets: false);

        Assert.Empty(none.Children);
        Assert.False(none.ChildAgesMatter);
        Assert.Equal(0m, none.Total);
        Assert.False(free.ChildAgesMatter);
        Assert.Equal(0m, free.Total);
    }

    [Fact]
    public void Quote_Pets_ChargesPerStayOrPerNightAsTheHostSet()
    {
        var perStay = StaySupplements.Quote([], 30m, PetFeeUnit.PerStay, nights: 7, children: 0, childrenAges: null, pets: true);
        var perNight = StaySupplements.Quote([], 5.5m, PetFeeUnit.PerNight, nights: 7, children: 0, childrenAges: null, pets: true);
        var unitNotSet = StaySupplements.Quote([], 30m, null, nights: 7, children: 0, childrenAges: null, pets: true);
        var noPets = StaySupplements.Quote([], 30m, PetFeeUnit.PerNight, nights: 7, children: 0, childrenAges: null, pets: false);
        var noFee = StaySupplements.Quote([], null, PetFeeUnit.PerNight, nights: 7, children: 0, childrenAges: null, pets: true);

        Assert.Equal(new PetSupplement(PetFeeUnit.PerStay, 1, 30m), perStay.Pets);
        Assert.Equal(30m, perStay.Total);
        Assert.Equal(new PetSupplement(PetFeeUnit.PerNight, 7, 5.5m), perNight.Pets);
        Assert.Equal(38.5m, perNight.Total);
        Assert.Equal(30m, unitNotSet.Total);
        Assert.Null(noPets.Pets);
        Assert.Null(noFee.Pets);
    }

    [Fact]
    public void Normalize_ValidBands_SortsThemAndRoundsTheAmounts()
    {
        var bands = ChildRateBands.Normalize([new ChildRateBand(13, 17, 20.005m), new ChildRateBand(0, 2, 0m)]);

        Assert.Equal([new ChildRateBand(0, 2, 0m), new ChildRateBand(13, 17, 20.01m)], bands);
        Assert.Empty(ChildRateBands.Normalize(null));
    }

    [Theory]
    [InlineData(0, 5, 3, 17)]
    [InlineData(5, 3, 6, 17)]
    [InlineData(0, 18, 19, 20)]
    [InlineData(-1, 5, 6, 17)]
    public void Normalize_OverlappingOrOutOfRangeBands_AreRefused(int from1, int to1, int from2, int to2)
    {
        var ex = Assert.Throws<DomainRuleException>(() =>
            ChildRateBands.Normalize([new ChildRateBand(from1, to1, 10m), new ChildRateBand(from2, to2, 10m)]));

        Assert.Equal(ChildRateBands.InvalidCode, ex.Code);
    }

    [Fact]
    public void Normalize_TooManyBandsOrAnAmountOutOfRange_AreRefused()
    {
        Assert.Throws<DomainRuleException>(() => ChildRateBands.Normalize(
            [new ChildRateBand(0, 2, 0m), new ChildRateBand(3, 5, 1m), new ChildRateBand(6, 9, 2m), new ChildRateBand(10, 17, 3m)]));
        Assert.Throws<DomainRuleException>(() => ChildRateBands.Normalize([new ChildRateBand(0, 17, 1000.01m)]));
        Assert.Throws<DomainRuleException>(() => ChildRateBands.Normalize([new ChildRateBand(0, 17, -1m)]));
    }

    [Fact]
    public void SerializeAndParse_RoundTripTheBands()
    {
        var json = ChildRateBands.Serialize(ThreeBands);

        Assert.Equal(ThreeBands, ChildRateBands.Parse(json));
        Assert.Null(ChildRateBands.Serialize([]));
        Assert.Empty(ChildRateBands.Parse(null));
        Assert.Empty(ChildRateBands.Parse("not json"));
    }

    [Fact]
    public void Lines_WithSupplementsAndADiscount_AddUpToTheTotalAndLeaveTheSupplementsWhole()
    {
        var lodging = StayPricing.Lodging(new DateOnly(2026, 10, 12), 7, 100m, 0m, discountTiers: [new StayDiscountTier(7, 10m)]);
        var supplements = StaySupplements.Quote(ThreeBands, 30m, PetFeeUnit.PerStay, nights: 7, children: 2, childrenAges: [8, 15], pets: true);
        var basePrice = lodging.NetTotal + 50m + supplements.Total;
        var tax = new TouristTaxQuote(TouristTaxQuoteStatus.Calculated, 24m, 7, 4, true, [], []);
        var start = new DateTime(2026, 10, 12, 0, 0, 0, DateTimeKind.Utc);
        var quote = new DirectBookingQuote(
            Guid.NewGuid(), start, start.AddDays(7), 7, 100m, 50m, basePrice, tax, basePrice + 24m, "EUR", start.AddDays(-7),
            new DirectBookingPaymentOptions(false, null, null), lodging)
        {
            Supplements = supplements,
        };

        var lines = StayPricing.Lines(quote);

        Assert.Equal(
            [QuoteLineKind.Nights, QuoteLineKind.LengthOfStayDiscount, QuoteLineKind.ChildrenSupplement, QuoteLineKind.ChildrenSupplement,
                QuoteLineKind.PetSupplement, QuoteLineKind.CleaningFee, QuoteLineKind.TouristTax, QuoteLineKind.Total],
            lines.Select(line => line.Kind));
        Assert.Equal(new QuoteLine(QuoteLineKind.LengthOfStayDiscount, null, null, -7000), lines[1]);
        Assert.Equal(new QuoteLine(QuoteLineKind.ChildrenSupplement, 1, 1000, 7000) { FromAge = 3, ToAge = 12 }, lines[2]);
        Assert.Equal(new QuoteLine(QuoteLineKind.ChildrenSupplement, 1, 2000, 14000) { FromAge = 13, ToAge = 17 }, lines[3]);
        Assert.Equal(new QuoteLine(QuoteLineKind.PetSupplement, 1, 3000, 3000), lines[4]);
        Assert.Equal(94400, lines[^1].AmountCents);
        Assert.Equal(lines[^1].AmountCents, lines.Take(lines.Count - 1).Sum(line => line.AmountCents));
    }
}
