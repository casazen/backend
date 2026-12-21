using Casazen.Core.Entities;
using Casazen.Core.Options;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using OptionsOf = Microsoft.Extensions.Options.Options;

namespace Casazen.Tests.Unit.Services;

public class TouristTaxQuoteSwissTests
{
    private static readonly DateOnly CheckIn = new(2026, 12, 10);

    private const string Ascona = "5091";
    private const string Chur = "3901";

    private static readonly SwissTouristTaxOptions Rules = new()
    {
        Rules = [new SwissTouristTaxRuleOptions { Canton = "TI", RatePerPersonPerNight = 2.00m, ValidFrom = new DateOnly(2025, 1, 1), SourceUrl = "https://example.test/ti" }],
    };

    [Fact]
    public async Task QuoteSwissAsync_TicinoAdultsAndChildren_TaxesTheAdultsAndTheChildrenFrom14InFrancs()
    {
        await using var db = await CreateContextAsync();
        var repository = new Mock<ITouristTaxRateRepository>(MockBehavior.Strict);

        var quote = await Service(db, repository).QuoteSwissAsync(Place(Ascona), Stay(nights: 3, adults: 2, ages: [9, 15]));

        Assert.Equal(TouristTaxQuoteStatus.Calculated, quote.Status);
        Assert.Equal(18.00m, quote.Amount);
        Assert.Equal(3, quote.TaxableNights);
        Assert.True(quote.AgeRulesApply);
        Assert.Equal(new SwissStayTouristTaxView("TI", SwissTouristTaxGap.None), quote.Switzerland);
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task QuoteSwissAsync_TicinoChildrenWithoutTheirAges_AsksTheAges()
    {
        await using var db = await CreateContextAsync();

        var quote = await Service(db).QuoteSwissAsync(Place(Ascona), new TouristTaxStay(CheckIn, CheckIn.AddDays(3), 2, 1));

        Assert.Equal(TouristTaxQuoteStatus.ChildAgesRequired, quote.Status);
        Assert.Null(quote.Amount);
        Assert.True(quote.AgeRulesApply);
        Assert.Equal("TI", quote.Switzerland?.Canton);
    }

    [Fact]
    public async Task QuoteSwissAsync_TicinoStayOfThreeMonths_IsNotQuotedPerNight()
    {
        await using var db = await CreateContextAsync();

        var quote = await Service(db).QuoteSwissAsync(Place(Ascona), Stay(nights: 92, adults: 1));

        Assert.Equal(TouristTaxQuoteStatus.RateUnavailable, quote.Status);
        Assert.Null(quote.Amount);
        Assert.Equal(new SwissStayTouristTaxView("TI", SwissTouristTaxGap.TicinoLongStay), quote.Switzerland);
    }

    [Fact]
    public async Task QuoteSwissAsync_CantonWithoutRule_NamesTheCantonAndQuotesNothing()
    {
        await using var db = await CreateContextAsync();

        var quote = await Service(db).QuoteSwissAsync(Place(Chur), Stay(nights: 3, adults: 2));

        Assert.Equal(TouristTaxQuoteStatus.RateUnavailable, quote.Status);
        Assert.Null(quote.Amount);
        Assert.False(quote.AgeRulesApply);
        Assert.Equal(new SwissStayTouristTaxView("GR", SwissTouristTaxGap.CantonRateUnknown), quote.Switzerland);
    }

    [Fact]
    public async Task QuoteSwissAsync_MunicipalityUnknown_NeverLooksUpAnItalianComuneOfTheSameName()
    {
        await using var db = await CreateContextAsync();
        var repository = new Mock<ITouristTaxRateRepository>(MockBehavior.Strict);
        var place = new SwissPlaceLookup(Guid.NewGuid(), "CH", null, null, "Como");

        var quote = await Service(db, repository).QuoteSwissAsync(place, Stay(nights: 3, adults: 2));

        Assert.Equal(TouristTaxQuoteStatus.RateUnavailable, quote.Status);
        Assert.Equal(new SwissStayTouristTaxView(null, SwissTouristTaxGap.MunicipalityUnknown), quote.Switzerland);
        repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task QuoteSwissAsync_RuleStartsDuringTheStay_TaxesOnlyTheNightsItCovers()
    {
        await using var db = await CreateContextAsync();
        var rules = new SwissTouristTaxOptions
        {
            Rules = [new SwissTouristTaxRuleOptions { Canton = "TI", RatePerPersonPerNight = 2.00m, ValidFrom = CheckIn.AddDays(1), SourceUrl = "https://example.test/ti" }],
        };
        var service = new TouristTaxQuoteService(Mock.Of<ITouristTaxRateRepository>(), NullLogger<TouristTaxQuoteService>.Instance, db, OptionsOf.Create(rules));

        var quote = await service.QuoteSwissAsync(Place(Ascona), Stay(nights: 3, adults: 1));

        Assert.Equal(4.00m, quote.Amount);
        Assert.Equal(2, quote.TaxableNights);
    }

    private static TouristTaxStay Stay(int nights, int adults, int[]? ages = null) =>
        new(CheckIn, CheckIn.AddDays(nights), adults, ages?.Length ?? 0, ages);

    private static SwissPlaceLookup Place(string municipality) => new(Guid.NewGuid(), "CH", municipality, "6612", "Ascona");

    private static TouristTaxQuoteService Service(AppDbContext db, Mock<ITouristTaxRateRepository>? repository = null) =>
        new((repository ?? new Mock<ITouristTaxRateRepository>()).Object, NullLogger<TouristTaxQuoteService>.Instance, db, OptionsOf.Create(Rules));

    private static async Task<AppDbContext> CreateContextAsync()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        db.SwissMunicipalities.AddRange(
            new SwissMunicipality { MunicipalityCode = Ascona, CantonCode = "TI", OfficialName = "Ascona" },
            new SwissMunicipality { MunicipalityCode = Chur, CantonCode = "GR", OfficialName = "Chur" });
        await db.SaveChangesAsync();
        return db;
    }
}
