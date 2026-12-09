using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class HostReportCurrencyTests
{
    private static readonly TimeProvider Clock = new FixedTimeProvider(HostScopeScenario.Now);

    private static readonly DateOnly October = new(2026, 10, 1);

    private static readonly DateOnly OctoberEnd = new(2026, 10, 31);

    private static DateTime Day(int day) => new(2026, 10, day, 0, 0, 0, DateTimeKind.Utc);

    private sealed record World(AppDbContext Db, HostScope Scope, HostDashboardService Service);

    private static Property Swiss(Property property)
    {
        property.Country = "CH";
        property.Currency = StayCurrency.SwissFranc;
        property.City = "Lugano";
        property.PostalCode = "6900";
        return property;
    }

    private static async Task<World> WorldAsync(params (string Name, bool Swiss, decimal[] Stays, decimal Paid)[] houses)
    {
        var db = HostScopeScenario.NewInMemoryDb();
        var orgId = Guid.NewGuid();
        var guest = new Guest { OrgId = orgId, FirstName = "Anna", LastName = "Verdi", Email = $"{Guid.NewGuid():N}@example.com" };
        db.Guests.Add(guest);
        foreach (var house in houses)
        {
            var property = HostScopeScenario.NewProperty(orgId, "auth0|titolare-valuta", house.Name);
            if (house.Swiss)
                Swiss(property);
            db.Properties.Add(property);

            var day = 2;
            foreach (var price in house.Stays)
            {
                var booking = new Booking
                {
                    OrgId = orgId,
                    PropertyId = property.Id,
                    GuestId = guest.Id,
                    Status = BookingStatus.Confirmed,
                    Source = BookingSource.Direct,
                    CheckInDate = Day(day),
                    CheckOutDate = Day(day + 2),
                    NumberOfGuests = 2,
                    BasePrice = price,
                    TotalPrice = price,
                };
                db.Bookings.Add(booking);
                if (house.Paid > 0m && day == 2)
                {
                    db.Payments.Add(new Payment
                    {
                        OrgId = orgId,
                        BookingId = booking.Id,
                        Amount = house.Paid,
                        Status = PaymentStatus.Completed,
                        ProcessedAt = Day(3).AddHours(10),
                    });
                }

                day += 3;
            }
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new World(db, new HostScope(orgId), new HostDashboardService(db, new ConfigurationBuilder().Build(), Clock));
    }

    private static HostOverviewQuery Home(string? currency = null, Guid? propertyId = null) =>
        new(HostDashboardPeriodKind.Month, October, PropertyId: propertyId, IncludeMoney: true, Currency: currency);

    [Fact]
    public async Task SwissOnlyOrg_ReportsAndHomeAreInFrancs()
    {
        var world = await WorldAsync(("Chalet Lugano", true, [300m, 200m], 250m), ("Rustico Ascona", true, [100m], 0m));

        var revenue = await world.Service.GetRevenueByPropertyAsync(world.Scope, new HostReportQuery(October, OctoberEnd));
        var channels = await world.Service.GetBookingsByChannelAsync(world.Scope, new HostReportQuery(October, OctoberEnd));
        var performance = await world.Service.GetPerformanceAsync(world.Scope, new HostPerformanceQuery(October, OctoberEnd));
        var trend = await world.Service.GetTrendAsync(world.Scope, new HostTrendQuery(October, OctoberEnd));
        var home = await world.Service.GetOverviewAsync(world.Scope, Home());
        var kpis = await world.Service.GetKpisAsync(
            world.Scope, new HostDashboardQuery(HostDashboardPeriodKind.Month, October, IncludeCollected: true));

        Assert.All(
            new[] { revenue.Currency, channels.Currency, performance.Currency, trend.Currency, home.Currency, kpis.Currency },
            currency => Assert.Equal("CHF", currency));
        Assert.Equal(new[] { "CHF" }, revenue.Currencies);
        Assert.Equal(new[] { "CHF" }, home.Currencies);
        Assert.Equal(600m, revenue.Amount);
        Assert.Equal(600m, performance.Total.Figures.Revenue);
        Assert.Equal(600m, home.Revenue!.Amount);
        Assert.Equal(250m, home.Collected!.Amount);
        Assert.Equal(600m, kpis.Revenue);
    }

    [Fact]
    public async Task MixedOrg_NeverAddsUpFrancsAndEuros_AndSaysWhichCurrenciesItHas()
    {
        var world = await WorldAsync(
            ("Trullo", false, [300m], 100m),
            ("Casa Bianca", false, [200m], 0m),
            ("Chalet Lugano", true, [1000m], 900m));
        var report = new HostReportQuery(October, OctoberEnd);

        var euros = await world.Service.GetRevenueByPropertyAsync(world.Scope, report);
        var francs = await world.Service.GetRevenueByPropertyAsync(world.Scope, report with { Currency = "CHF" });

        Assert.Equal("EUR", euros.Currency);
        Assert.Equal(new[] { "CHF", "EUR" }, euros.Currencies);
        Assert.Equal(500m, euros.Amount);
        Assert.Equal(new[] { "Casa Bianca", "Trullo" }, euros.Rows.Select(r => r.PropertyName));
        Assert.Equal("CHF", francs.Currency);
        Assert.Equal(new[] { "CHF", "EUR" }, francs.Currencies);
        Assert.Equal(1000m, francs.Amount);
        Assert.Equal(new[] { "Chalet Lugano" }, francs.Rows.Select(r => r.PropertyName));

        var channelsInEuros = await world.Service.GetBookingsByChannelAsync(world.Scope, report);
        var channelsInFrancs = await world.Service.GetBookingsByChannelAsync(world.Scope, report with { Currency = "CHF" });
        Assert.Equal((500m, 2, "EUR"), (channelsInEuros.Revenue, channelsInEuros.BookingCount, channelsInEuros.Currency));
        Assert.Equal((1000m, 1, "CHF"), (channelsInFrancs.Revenue, channelsInFrancs.BookingCount, channelsInFrancs.Currency));

        var performance = await world.Service.GetPerformanceAsync(
            world.Scope, new HostPerformanceQuery(October, OctoberEnd, GroupBy: HostPerformanceGroupBy.Property));
        var performanceInFrancs = await world.Service.GetPerformanceAsync(
            world.Scope, new HostPerformanceQuery(October, OctoberEnd, GroupBy: HostPerformanceGroupBy.Property, Currency: "CHF"));
        Assert.Equal(500m, performance.Total.Figures.Revenue);
        Assert.Equal(2 * 31, performance.Total.Figures.AvailableNights);
        Assert.Equal(new[] { "CHF", "EUR" }, performance.Currencies);
        Assert.Equal(1000m, performanceInFrancs.Total.Figures.Revenue);
        Assert.Equal(31, performanceInFrancs.Total.Figures.AvailableNights);
        Assert.Equal(new[] { "Chalet Lugano" }, performanceInFrancs.Rows.Select(r => r.Label));

        var trend = await world.Service.GetTrendAsync(world.Scope, new HostTrendQuery(October, OctoberEnd, Currency: "CHF"));
        Assert.Equal("CHF", trend.Currency);
        Assert.Equal(1000m, trend.Series.Single().Points.Sum(p => p.Figures.Revenue));

        var owners = await new OwnerReportService(world.Db, world.Service)
            .GetByOwnerAsync(world.Scope, new HostPerformanceQuery(October, OctoberEnd, Currency: "CHF"));
        Assert.Equal(("CHF", 1000m), (owners.Currency, owners.Total.Revenue));
        Assert.Equal(new[] { "CHF", "EUR" }, owners.Currencies);
    }

    [Fact]
    public async Task MixedOrg_HomeMoneyIsOfOneCurrency_TheOtherFiguresOfTheWholeScope()
    {
        var world = await WorldAsync(
            ("Trullo", false, [300m], 100m),
            ("Casa Bianca", false, [200m], 0m),
            ("Chalet Lugano", true, [1000m], 900m));

        var home = await world.Service.GetOverviewAsync(world.Scope, Home());
        var homeInFrancs = await world.Service.GetOverviewAsync(world.Scope, Home("chf"));
        var kpisInFrancs = await world.Service.GetKpisAsync(
            world.Scope, new HostDashboardQuery(HostDashboardPeriodKind.Month, October, IncludeCollected: true, Currency: "CHF"));

        Assert.Equal(("EUR", 500m, 100m), (home.Currency, home.Revenue!.Amount, home.Collected!.Amount));
        Assert.Equal(new[] { "CHF", "EUR" }, home.Currencies);
        Assert.Equal(500m, home.Series!.Buckets.Sum(b => b.Amount));
        Assert.Equal(("CHF", 1000m, 900m), (homeInFrancs.Currency, homeInFrancs.Revenue!.Amount, homeInFrancs.Collected!.Amount));
        Assert.Equal(1000m, homeInFrancs.Series!.Buckets.Sum(b => b.Amount));
        Assert.Equal(3, homeInFrancs.PropertyCount);
        Assert.Equal(3 * 31, homeInFrancs.Occupancy.Occupancy.AvailableNights);
        Assert.Equal(3, homeInFrancs.DirectShare.Stays);
        Assert.Equal(("CHF", 1000m, 900m), (kpisInFrancs.Currency, kpisInFrancs.Revenue, kpisInFrancs.Collected!.Amount));
    }

    [Fact]
    public async Task MixedOrg_OnePropertyAsked_IsInItsOwnCurrency()
    {
        var world = await WorldAsync(("Trullo", false, [300m], 0m), ("Casa Bianca", false, [200m], 0m), ("Chalet Lugano", true, [1000m], 0m));
        var chalet = world.Db.Properties.Single(p => p.Name == "Chalet Lugano").Id;
        var trullo = world.Db.Properties.Single(p => p.Name == "Trullo").Id;

        var ofChalet = await world.Service.GetOverviewAsync(world.Scope, Home(propertyId: chalet));
        var ofTrulloAskedInFrancs = await world.Service.GetRevenueByPropertyAsync(
            world.Scope, new HostReportQuery(October, OctoberEnd, trullo, "CHF"));

        Assert.Equal(("CHF", 1000m), (ofChalet.Currency, ofChalet.Revenue!.Amount));
        Assert.Equal(new[] { "CHF" }, ofChalet.Currencies);
        Assert.Equal(("EUR", 300m), (ofTrulloAskedInFrancs.Currency, ofTrulloAskedInFrancs.Amount));
        Assert.Equal(new[] { "EUR" }, ofTrulloAskedInFrancs.Currencies);
    }

    [Fact]
    public async Task ItalianOnlyOrg_IsUnchanged_InEuros()
    {
        var world = await WorldAsync(("Trullo", false, [300m, 400m], 100m), ("Casa Bianca", false, [200m], 0m));

        var revenue = await world.Service.GetRevenueByPropertyAsync(world.Scope, new HostReportQuery(October, OctoberEnd, Currency: "CHF"));
        var home = await world.Service.GetOverviewAsync(world.Scope, Home());
        var kpis = await world.Service.GetKpisAsync(world.Scope, new HostDashboardQuery(HostDashboardPeriodKind.Month, October));

        Assert.Equal(("EUR", 900m), (revenue.Currency, revenue.Amount));
        Assert.Equal(new[] { "EUR" }, revenue.Currencies);
        Assert.Equal(("EUR", 900m, 100m), (home.Currency, home.Revenue!.Amount, home.Collected!.Amount));
        Assert.Equal(new[] { "EUR" }, home.Currencies);
        Assert.Equal(("EUR", 900m), (kpis.Currency, kpis.Revenue));
        Assert.All(kpis.RecentBookings, stay => Assert.Equal("EUR", stay.Currency));
    }

    [Fact]
    public async Task ReportFiles_SayTheCurrencyOfTheirAmounts()
    {
        var world = await WorldAsync(("Trullo", false, [300m], 0m), ("Chalet Lugano", true, [1000m], 0m));

        var euros = await world.Service.GetRevenueByPropertyAsync(world.Scope, new HostReportQuery(October, OctoberEnd));
        var francs = await world.Service.GetPerformanceAsync(world.Scope, new HostPerformanceQuery(October, OctoberEnd, Currency: "CHF"));

        Assert.Contains("Ricavo per competenza (€)", HostReportDocuments.Table(euros).Header);
        Assert.Contains("Ricavo per competenza (CHF)", HostReportDocuments.Table(francs, HostPerformanceGroupBy.None).Header);
        Assert.Contains("RevPAR (CHF)", HostReportDocuments.Table(francs, HostPerformanceGroupBy.None).Header);
        Assert.DoesNotContain(HostReportDocuments.Table(francs, HostPerformanceGroupBy.None).Header, h => h.Contains('€'));
    }

    [Fact]
    public async Task MixedOrg_CollectionsAndChannelCosts_AreOfOneCurrency_AndTheirFilesSayWhich()
    {
        var world = await WorldAsync(
            ("Trullo", false, [300m], 100m),
            ("Casa Bianca", false, [200m], 0m),
            ("Chalet Lugano", true, [1000m], 900m));
        var collections = new HostCollectionsReportService(world.Db, new ConfigurationBuilder().Build(), Clock);
        var channelCosts = new ChannelCostsReportService(world.Db, new NoModes());
        var report = new HostReportQuery(October, OctoberEnd);

        var collectedInEuros = await collections.GetCollectionsAsync(world.Scope, report);
        var collectedInFrancs = await collections.GetCollectionsAsync(world.Scope, report with { Currency = "CHF" });
        var costsInEuros = await channelCosts.GetChannelCostsAsync(world.Scope, report);
        var costsInFrancs = await channelCosts.GetChannelCostsAsync(world.Scope, report with { Currency = "CHF" });

        Assert.Equal(("EUR", 100m, 1), (collectedInEuros.Currency, collectedInEuros.Total.Amount, collectedInEuros.Total.PaymentCount));
        Assert.Equal(("CHF", 900m, 1), (collectedInFrancs.Currency, collectedInFrancs.Total.Amount, collectedInFrancs.Total.PaymentCount));
        Assert.Equal(100m, collectedInEuros.ByChannel.Sum(b => b.Amount));
        Assert.Equal(900m, collectedInFrancs.ByDate.Sum(b => b.Amount));
        Assert.Equal(new[] { "CHF", "EUR" }, collectedInEuros.Currencies);
        Assert.Equal(("EUR", 500m, 2), (costsInEuros.Currency, costsInEuros.Total.Gross, costsInEuros.Total.StayCount));
        Assert.Equal(("CHF", 1000m, 1), (costsInFrancs.Currency, costsInFrancs.Total.Gross, costsInFrancs.Total.StayCount));
        Assert.Equal(new[] { "CHF", "EUR" }, costsInFrancs.Currencies);

        var collectedHeaders = HostCollectionsReportDocuments.Tables(collectedInFrancs).SelectMany(t => t.Header).ToList();
        Assert.Contains("Incassato (CHF)", collectedHeaders);
        Assert.DoesNotContain(collectedHeaders, h => h.Contains('€'));
        Assert.Contains("Incassato (€)", HostCollectionsReportDocuments.Tables(collectedInEuros).SelectMany(t => t.Header));
        Assert.Contains("Lordo per competenza (€)", ChannelCostsReportDocuments.Table(costsInEuros).Header);
        Assert.Contains("Costo (CHF)", ChannelCostsReportDocuments.Table(costsInFrancs).Header);
        Assert.DoesNotContain(ChannelCostsReportDocuments.Table(costsInFrancs).Header, h => h.Contains('€'));
    }

    private sealed class NoModes : IChannelCommissionSettingsProvider
    {
        public Task<IReadOnlyDictionary<BookingSource, ChannelCommissionMode>> GetModesAsync(
            Guid orgId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<BookingSource, ChannelCommissionMode>>(new Dictionary<BookingSource, ChannelCommissionMode>());
    }

    [Theory]
    [InlineData(new[] { "CHF" }, null, "CHF")]
    [InlineData(new[] { "CHF", "CHF", "EUR" }, null, "CHF")]
    [InlineData(new[] { "CHF", "EUR" }, null, "EUR")]
    [InlineData(new[] { "EUR", "EUR", "CHF" }, "chf", "CHF")]
    [InlineData(new[] { "EUR" }, "CHF", "EUR")]
    [InlineData(new string[0], null, "EUR")]
    public void Choose_TheAskedCurrencyOfTheScope_OrTheOneOfMostProperties_EuroOnATie(string[] properties, string? asked, string expected)
    {
        var choice = ReportCurrencyRules.Choose(properties, asked);

        Assert.Equal(expected, choice.Currency);
        Assert.Equal(properties.Distinct().Order(StringComparer.Ordinal), choice.Currencies);
    }

    [Theory]
    [InlineData(null, true, null)]
    [InlineData(" ", true, null)]
    [InlineData("chf", true, "CHF")]
    [InlineData("EUR", true, "EUR")]
    [InlineData("USD", false, null)]
    public void TryParse_TakesTheSupportedCurrencies_RefusesTheRest(string? value, bool ok, string? expected)
    {
        Assert.Equal(ok, ReportCurrencyRules.TryParse(value, out var currency));
        Assert.Equal(expected, currency);
    }
}
