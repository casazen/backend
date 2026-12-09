using Casazen.Core.Documents;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Data.Seeds;
using Casazen.Infrastructure.Repositories;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using OptionsOf = Microsoft.Extensions.Options.Options;

namespace Casazen.Tests.Unit.Services;

public class StayTouristTaxSwissTests
{
    private static readonly DateTime CheckIn = new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);

    private const string Ascona = "5091";
    private const string Chur = "3901";

    private static readonly SwissTouristTaxOptions Rules = new()
    {
        Rules = [new SwissTouristTaxRuleOptions { Canton = "TI", RatePerPersonPerNight = 2.00m, ValidFrom = new DateOnly(2025, 1, 1), SourceUrl = "https://example.test/ti" }],
        PlatformCollected = [BookingSource.Airbnb],
    };

    [Fact]
    public async Task GetAsync_TicinoStay_TaxOfTheCantonInFrancsWithTheMinorExemptByAge()
    {
        await using var db = await CreateContextAsync();
        var booking = await SeedSwissStayAsync(db, Ascona, BookingSource.Direct, nights: 3, 40, 38, 9);
        var service = Service(db);

        var view = await service.GetAsync(booking.Id);

        Assert.Equal(TouristTaxQuoteStatus.Calculated, view.Status);
        Assert.Equal(TouristTaxRateSource.Canton, view.RateSource);
        Assert.False(view.MissingRate);
        Assert.Equal("CHF", view.Currency);
        Assert.Equal(new SwissStayTouristTaxView("TI", SwissTouristTaxGap.None), view.Switzerland);
        Assert.Equal(12.00m, view.Total);
        Assert.Equal(12.00m, view.AmountDue);
        Assert.Equal(TouristTaxCollector.Host, view.Collector);
        Assert.False(view.CollectorNeeded);
        Assert.True(view.AgeRulesApply);
        Assert.Empty(view.Reasons);
        Assert.Equal([6.00m, 6.00m, 0m], view.Guests.OrderBy(g => g.Position).Select(g => g.Amount));
        var minor = view.Guests.Single(g => g.Position == 2);
        Assert.Equal(TouristTaxExemptionKind.Age, minor.ExemptionKind);
        Assert.Equal(TouristTaxExemptionReason.MinorAgeCode, minor.ExemptionCode);
    }

    [Fact]
    public async Task ConfirmAsync_TicinoStay_KeepsTheCantonalTaxOnceAndStaysCurrent()
    {
        await using var db = await CreateContextAsync();
        var booking = await SeedSwissStayAsync(db, Ascona, BookingSource.Direct, nights: 3, 40, 9);
        var service = Service(db);

        var first = await service.ConfirmAsync(booking.Id, "auth0|host");
        var second = await service.ConfirmAsync(booking.Id, "auth0|host");

        var record = await db.StayTouristTaxes.Include(t => t.Guests).SingleAsync(t => t.BookingId == booking.Id);
        Assert.Equal(6.00m, record.Total);
        Assert.Equal(6.00m, record.AmountDue);
        Assert.Equal(TouristTaxCollector.Host, record.Collector);
        Assert.Null(record.ChannelRuleId);
        Assert.Equal(TouristTaxExemptionKind.Age, record.Guests.Single(g => g.Position == 1).ExemptionKind);
        Assert.Equal(first.ConfirmedAt, second.ConfirmedAt);
        Assert.False(second.Stale);
    }

    [Fact]
    public async Task GetAsync_SwissMunicipalityUnknown_NoAmountAndNeverTheComuneModel()
    {
        await using var db = await CreateContextAsync();
        db.TouristTaxRates.Add(TouristTaxRateSeed.BuildRates().Single(r => r.City == "Como"));
        var booking = await SeedSwissStayAsync(db, null, BookingSource.Direct, nights: 3, 40, 38);
        booking.Property.City = "Como";
        await db.SaveChangesAsync();
        var service = Service(db);

        var view = await service.GetAsync(booking.Id);

        Assert.Equal(TouristTaxQuoteStatus.RateUnavailable, view.Status);
        Assert.True(view.MissingRate);
        Assert.Equal(TouristTaxRateSource.None, view.RateSource);
        Assert.Equal(new SwissStayTouristTaxView(null, SwissTouristTaxGap.MunicipalityUnknown), view.Switzerland);
        Assert.Null(view.Total);
        Assert.All(view.Guests, g => Assert.Null(g.Amount));
        var refused = await Assert.ThrowsAsync<DomainRuleException>(() => service.ConfirmAsync(booking.Id, "auth0|host"));
        Assert.Equal(StayTouristTaxService.NotCalculableCode, refused.Code);
    }

    [Fact]
    public async Task GetAsync_MunicipalityDerivedFromPostalCodeAndCity_IsTheCantonOfThePoliceNotification()
    {
        await using var db = await CreateContextAsync();
        db.SwissLocalities.Add(new SwissLocality
        {
            PostalCode = "6612",
            AddOn = "00",
            Name = "Ascona",
            NormalizedName = SwissLocality.NormalizeName("Ascona"),
            MunicipalityCode = Ascona,
            CantonCode = "TI",
        });
        var booking = await SeedSwissStayAsync(db, null, BookingSource.Direct, nights: 3, 40, 38);

        var view = await Service(db).GetAsync(booking.Id);

        Assert.Equal(TouristTaxQuoteStatus.Calculated, view.Status);
        Assert.Equal(new SwissStayTouristTaxView("TI", SwissTouristTaxGap.None), view.Switzerland);
        Assert.Equal(12.00m, view.Total);
    }

    [Fact]
    public async Task GetAsync_CantonWithoutRules_SaysWhichCanton()
    {
        await using var db = await CreateContextAsync();
        var booking = await SeedSwissStayAsync(db, Chur, BookingSource.Direct, nights: 3, 40);

        var view = await Service(db).GetAsync(booking.Id);

        Assert.True(view.MissingRate);
        Assert.Equal(new SwissStayTouristTaxView("GR", SwissTouristTaxGap.CantonRateUnknown), view.Switzerland);
    }

    [Fact]
    public async Task GetAsync_TicinoStayOfThreeMonths_IsTheFlatChargeNotAnEstimate()
    {
        await using var db = await CreateContextAsync();
        var booking = await SeedSwissStayAsync(db, Ascona, BookingSource.Direct, nights: 92, 40);

        var view = await Service(db).GetAsync(booking.Id);

        Assert.True(view.MissingRate);
        Assert.Null(view.Total);
        Assert.Equal(new SwissStayTouristTaxView("TI", SwissTouristTaxGap.TicinoLongStay), view.Switzerland);
    }

    [Fact]
    public async Task GetAsync_PortalThatCollectsTheTax_NothingToCollectAndNoQuestion()
    {
        await using var db = await CreateContextAsync();
        var booking = await SeedSwissStayAsync(db, Ascona, BookingSource.Airbnb, nights: 3, 40, 38);
        var service = Service(db);

        var view = await service.GetAsync(booking.Id);

        Assert.Equal(TouristTaxCollector.Channel, view.Collector);
        Assert.Equal(TouristTaxCollectorSource.Default, view.CollectorSource);
        Assert.False(view.CollectorNeeded);
        Assert.Equal(12.00m, view.Total);
        Assert.Equal(0m, view.AmountDue);
        var refused = await Assert.ThrowsAsync<DomainRuleException>(() => service.SetCollectorAsync(booking.Id, TouristTaxCollector.Host, "auth0|host"));
        Assert.Equal(StayTouristTaxService.CollectorNotApplicableCode, refused.Code);
    }

    [Fact]
    public async Task GetAsync_ChannelTheIssuerDidNotList_TheHostCollects()
    {
        await using var db = await CreateContextAsync();
        var booking = await SeedSwissStayAsync(db, Ascona, BookingSource.BookingCom, nights: 3, 40);

        var view = await Service(db).GetAsync(booking.Id);

        Assert.Equal(TouristTaxCollector.Host, view.Collector);
        Assert.False(view.CollectorNeeded);
        Assert.Equal(6.00m, view.AmountDue);
    }

    [Fact]
    public async Task SetExemptionsAsync_SwissStay_RefusesAReasonOfAnItalianComune()
    {
        await using var db = await CreateContextAsync();
        var booking = await SeedSwissStayAsync(db, Ascona, BookingSource.Direct, nights: 3, 40);

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() =>
            Service(db).SetExemptionsAsync(booking.Id, [new GuestExemption(0, TouristTaxExemptionReason.ResidentCode)], "auth0|host"));

        Assert.Equal(StayTouristTaxService.ExemptionUnknownCode, refused.Code);
    }

    [Fact]
    public async Task GetAsync_ItalianStay_InEuroWithoutTheSwissBlock()
    {
        await using var db = await CreateContextAsync();
        db.TouristTaxRates.Add(TouristTaxRateSeed.BuildRates().Single(r => r.City == "Como"));
        var booking = await SeedSwissStayAsync(db, null, BookingSource.Direct, nights: 3, 40);
        booking.Property.Country = "IT";
        booking.Property.Currency = "EUR";
        booking.Property.City = "Como";
        booking.Property.ComuneIstatCode = "013075";
        await db.SaveChangesAsync();

        var view = await Service(db).GetAsync(booking.Id);

        Assert.Equal("EUR", view.Currency);
        Assert.Null(view.Switzerland);
        Assert.Equal(TouristTaxRateSource.Official, view.RateSource);
    }

    private static StayTouristTaxService Service(AppDbContext db) =>
        new(
            db,
            new StayGuestService(db, new AlloggiatiCodeTableService(db, NullLogger<AlloggiatiCodeTableService>.Instance)),
            new TouristTaxQuoteService(new TouristTaxRateRepository(db), NullLogger<TouristTaxQuoteService>.Instance, db),
            new GuestDocumentLineBuilder(db, Mock.Of<IDocumentTexts>(), OptionsOf.Create(new FiscalDocumentRulesOptions()), OptionsOf.Create(Rules)),
            OptionsOf.Create(Rules),
            NullLogger<StayTouristTaxService>.Instance);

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

    private static async Task<Booking> SeedSwissStayAsync(AppDbContext db, string? municipality, BookingSource source, int nights, params int[] ages)
    {
        var orgId = Guid.NewGuid();
        db.Orgs.Add(new OrgEntity { Id = orgId, Name = "Org", Slug = $"org-{orgId:N}", DisplayName = "Org" });
        var property = new Property
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            OwnerId = "auth0|host",
            Name = "Casa Test",
            Address = "Via Test 1",
            City = "Ascona",
            PostalCode = "6612",
            Country = "CH",
            Currency = "CHF",
            SwissMunicipalityCode = municipality,
            NightlyRate = 100m,
            MaxGuests = 4,
        };
        var booker = new Guest { Id = Guid.NewGuid(), OrgId = orgId, FirstName = "Anna", LastName = "Bianchi", Email = "anna@example.com" };
        var booking = new Booking
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Property = property,
            PropertyId = property.Id,
            Guest = booker,
            GuestId = booker.Id,
            CheckInDate = CheckIn,
            CheckOutDate = CheckIn.AddDays(nights),
            Status = BookingStatus.Confirmed,
            Source = source,
            NumberOfGuests = ages.Length,
            NumberOfAdults = ages.Count(age => age >= 18),
            NumberOfChildren = ages.Count(age => age < 18),
            BasePrice = 300m,
            TotalPrice = 300m,
        };
        db.AddRange(property, booker, booking);
        for (var position = 0; position < ages.Length; position++)
        {
            db.StayGuests.Add(new StayGuest
            {
                BookingId = booking.Id,
                OrgId = orgId,
                Position = position,
                Type = ages.Length == 1 ? StayGuestType.SingleGuest : position == 0 ? StayGuestType.HeadOfFamily : StayGuestType.FamilyMember,
                FirstName = "Ospite",
                LastName = "Test",
                Gender = Gender.Female,
                DateOfBirth = CheckIn.AddYears(-ages[position]).AddDays(-30),
            });
        }

        await db.SaveChangesAsync();
        return booking;
    }
}
