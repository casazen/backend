using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Casazen.Tests.Integration.Dashboard.Reports;

public sealed class ReportSuitePostgresTests : IClassFixture<ReportSuitePostgresTests.Factory>
{
    private const string Year = "from=2026-01-01&to=2026-12-31";

    private static readonly string[] Views = ["overview", "revenue", "occupancy", "channels"];

    private readonly Factory _factory;

    public ReportSuitePostgresTests(Factory factory) => _factory = factory;

    [PostgresFact]
    public async Task Overview_GivesTheNumbersWorkedOutByHand_AgainstTheYearBefore()
    {
        var world = await SeedYearAsync();
        using var host = _factory.CreateAuthenticatedClient(world.Host, "PropertyOwner");

        var answer = await GetAsync(host, "overview", Year);
        var overview = answer.GetProperty("overview");
        var current = overview.GetProperty("current");

        // Ulivo: 400 (4 nights) + 600 (3 nights) + 200 of the 500 across New Year (2 of 5 nights) + 3 nights without a price.
        Assert.Equal(1200m, current.GetProperty("revenue").GetDecimal());
        Assert.Equal(12, current.GetProperty("soldNights").GetInt32());
        Assert.Equal((2 * 365) - 5, current.GetProperty("availableNights").GetInt32());
        Assert.Equal(133.33m, current.GetProperty("adr").GetDecimal());
        Assert.Equal(1.66m, current.GetProperty("revPar").GetDecimal());
        Assert.Equal((4, 1), (current.GetProperty("stays").GetInt32(), current.GetProperty("unpricedStays").GetInt32()));
        Assert.Equal(800m, overview.GetProperty("previous").GetProperty("revenue").GetDecimal());

        var buckets = overview.GetProperty("buckets").EnumerateArray().ToList();
        Assert.Equal(12, buckets.Count);
        Assert.Equal(1200m, buckets.Sum(b => b.GetProperty("revenue").GetDecimal()));
        Assert.Equal((200m, 14), (buckets[11].GetProperty("revenue").GetDecimal(), buckets[11].GetProperty("daysLeft").GetInt32()));

        // January to March 2027: the other 300 of the stay across New Year. A year ago, on the same day: the 350 and the 250 made in
        // October and cancelled only on 30 December, not the 90 made on 20 December.
        var booked = overview.GetProperty("booked");
        Assert.Equal(("2027-01-01", "2027-03-31"), (booked.GetProperty("from").GetString(), booked.GetProperty("to").GetString()));
        Assert.Equal((300m, 600m), (booked.GetProperty("revenue").GetDecimal(), booked.GetProperty("previous").GetDecimal()));

        var ulivo = overview.GetProperty("properties").EnumerateArray().First(p => p.GetProperty("name").GetString() == "Casa Ulivo");
        Assert.Equal((1200m, 800m), (ulivo.GetProperty("revenue").GetDecimal(), ulivo.GetProperty("previousRevenue").GetDecimal()));
        Assert.Equal(["Loft Franchi"], Names(answer.GetProperty("frame").GetProperty("otherCurrency")));
    }

    [PostgresFact]
    public async Task Suite_FrancsAreAReportOfTheirOwn()
    {
        var world = await SeedYearAsync();
        using var host = _factory.CreateAuthenticatedClient(world.Host, "PropertyOwner");

        var answer = await GetAsync(host, "overview", Year + "&currency=CHF");

        Assert.Equal("CHF", answer.GetProperty("frame").GetProperty("currency").GetString());
        Assert.Equal(["CHF", "EUR"], answer.GetProperty("frame").GetProperty("currencies").EnumerateArray().Select(c => c.GetString()!).Order());
        Assert.Equal(["Loft Franchi"], Names(answer.GetProperty("overview").GetProperty("properties")));
        Assert.Equal(900m, answer.GetProperty("overview").GetProperty("current").GetProperty("revenue").GetDecimal());
    }

    [PostgresFact]
    public async Task Revenue_CountsWhatWasLostAndNotTheRequestsThatNeverBecameAStay()
    {
        var world = await SeedYearAsync();
        using var host = _factory.CreateAuthenticatedClient(world.Host, "PropertyOwner");

        var revenue = (await GetAsync(host, "revenue", Year)).GetProperty("revenue");

        Assert.Equal(
            (240m + 350m + 250m + 90m, 4),
            (revenue.GetProperty("lost").GetProperty("revenue").GetDecimal(), revenue.GetProperty("lost").GetProperty("stays").GetInt32()));
        Assert.Equal(500m, revenue.GetProperty("averages").GetProperty("stayValue").GetDecimal());
        Assert.Equal(3.8m, revenue.GetProperty("averages").GetProperty("stayNights").GetDecimal());
        Assert.Equal(6, revenue.GetProperty("booked").GetArrayLength());
        var pickup = Assert.Single(revenue.GetProperty("pickup").GetProperty("rows").EnumerateArray());
        Assert.Equal((5, 500m, 2, 240m), (
            pickup.GetProperty("newNights").GetInt32(), pickup.GetProperty("newRevenue").GetDecimal(),
            pickup.GetProperty("lostNights").GetInt32(), pickup.GetProperty("lostRevenue").GetDecimal()));
    }

    [PostgresFact]
    public async Task Occupancy_TellsTheNightsOfNextMonthAndNoAmount()
    {
        var world = await SeedYearAsync();
        using var host = _factory.CreateAuthenticatedClient(world.Host, "PropertyOwner");

        var occupancy = (await GetAsync(host, "occupancy", Year)).GetProperty("occupancy");

        // Two properties by 31 nights: 3 sold at New Year and the 6th taken by a calendar, two closed, the 4th and the 5th too few for
        // a minimum of three.
        var month = occupancy.GetProperty("nextMonth");
        Assert.Equal((62, 56, 2, 2, 2), (
            month.GetProperty("nights").GetInt32(), month.GetProperty("free").GetInt32(), month.GetProperty("isolated").GetInt32(),
            month.GetProperty("closed").GetInt32(), month.GetProperty("longestGap").GetInt32()));
        Assert.Equal([0, 3, 1, 0], occupancy.GetProperty("lengths").EnumerateArray().Select(l => l.GetProperty("stays").GetInt32()));
        Assert.DoesNotContain("revenue", occupancy.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"adr\"", occupancy.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [PostgresFact]
    public async Task Channels_UseTheReportedCommissionAndEstimateTheOthers()
    {
        var world = await SeedYearAsync();
        using var host = _factory.CreateAuthenticatedClient(world.Host, "PropertyOwner");

        var channels = (await GetAsync(host, "channels", Year)).GetProperty("channels");
        var rows = channels.GetProperty("rows").EnumerateArray().ToDictionary(r => r.GetProperty("channel").GetString()!);

        Assert.Equal((600m, 90m, 510m, 170m), Money(rows["Airbnb"]));
        Assert.Equal((400m, 60m, 340m, 85m), Money(rows["BookingCom"]));
        Assert.Equal(1, rows["BookingCom"].GetProperty("estimatedStays").GetInt32());
        Assert.Equal((200m, 0m, 200m, 100m), Money(rows["Direct"]));
        Assert.Equal(1, rows["Other"].GetProperty("stays").GetInt32());

        static (decimal, decimal, decimal, decimal) Money(JsonElement row) => (
            row.GetProperty("revenue").GetDecimal(), row.GetProperty("commission").GetDecimal(), row.GetProperty("net").GetDecimal(),
            row.GetProperty("netPerNight").GetDecimal());
    }

    [PostgresFact]
    public async Task Suite_AnotherHost_SeesNothingAndCannotAskForTheProperty()
    {
        var world = await SeedYearAsync();
        var stranger = $"auth0|report-{Guid.NewGuid():N}";
        await _factory.SeedPropertyAsync(stranger);
        using var client = _factory.CreateAuthenticatedClient(stranger, "PropertyOwner");

        foreach (var view in Views)
        {
            var text = (await GetAsync(client, view, Year)).GetRawText();
            Assert.DoesNotContain("Casa Ulivo", text, StringComparison.Ordinal);
            Assert.DoesNotContain(world.Ulivo.ToString(), text, StringComparison.OrdinalIgnoreCase);

            using var asked = await client.GetAsync($"/api/reports/suite/{view}?{Year}&propertyId={world.Ulivo}");
            Assert.Equal(HttpStatusCode.NotFound, asked.StatusCode);
        }
    }

    [PostgresFact]
    public async Task Overview_AccountantWithoutTheStatementsOfTheOwners_DoesNotSeeTheShareOfTheAgency()
    {
        var world = await SeedYearAsync();
        var accountant = await OrgTeamHttp.AddMemberAsync(_factory, world.OrgId, OrgRole.Accountant, ["short-rent"]);
        using var client = _factory.CreateAuthenticatedClient(accountant);

        var overview = (await GetAsync(client, "overview", Year)).GetProperty("overview");

        Assert.Equal(1200m, overview.GetProperty("current").GetProperty("revenue").GetDecimal());
        Assert.False(overview.TryGetProperty("agencyShare", out var share) && share.ValueKind != JsonValueKind.Null);
        Assert.False(overview.TryGetProperty("previousAgencyShare", out var before) && before.ValueKind != JsonValueKind.Null);
    }

    [PostgresFact]
    public async Task Suite_CollaboratorOfOneProperty_ReadsOnlyThatOneAndNoMoney()
    {
        var world = await SeedYearAsync();
        var collaborator = await OrgTeamHttp.AddMemberAsync(_factory, world.OrgId, OrgRole.Collaborator, ["short-rent"]);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = world.OrgId, UserId = collaborator, PropertyId = world.Darsena });
            (await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == collaborator)).PropertyScope = PropertyScope.Selected;
            await db.SaveChangesAsync();
        }

        using var client = _factory.CreateAuthenticatedClient(collaborator);

        var occupancy = await GetAsync(client, "occupancy", Year);
        using var hidden = await client.GetAsync($"/api/reports/suite/occupancy?{Year}&propertyId={world.Ulivo}");

        Assert.Contains("Casa Darsena", occupancy.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("Casa Ulivo", occupancy.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0, occupancy.GetProperty("occupancy").GetProperty("current").GetProperty("soldNights").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        foreach (var view in Views.Where(v => v != "occupancy"))
        {
            using var money = await client.GetAsync($"/api/reports/suite/{view}?{Year}");
            Assert.Equal(HttpStatusCode.Forbidden, money.StatusCode);
        }
    }

    [PostgresTheory]
    [InlineData("", HttpStatusCode.BadRequest, "report_invalid_period")]
    [InlineData("from=2026-02-01&to=2026-01-01", HttpStatusCode.BadRequest, "report_invalid_period")]
    [InlineData("from=2020-01-01&to=2026-12-31", HttpStatusCode.UnprocessableEntity, "report_period_too_long")]
    [InlineData(Year + "&compare=market", HttpStatusCode.BadRequest, "report_invalid_compare")]
    [InlineData(Year + "&currency=lire", HttpStatusCode.BadRequest, "report_invalid_currency")]
    public async Task Suite_WrongFilters_AreToldApart(string query, HttpStatusCode status, string code)
    {
        var hostId = $"auth0|report-{Guid.NewGuid():N}";
        await _factory.SeedPropertyAsync(hostId);
        using var host = _factory.CreateAuthenticatedClient(hostId, "PropertyOwner");

        using var response = await host.GetAsync($"/api/reports/suite/overview?{query}");

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    private static List<string> Names(JsonElement list) =>
        list.EnumerateArray().Select(p => p.ValueKind == JsonValueKind.String ? p.GetString()! : p.GetProperty("name").GetString()!).ToList();

    private static async Task<JsonElement> GetAsync(HttpClient client, string view, string query)
    {
        using var response = await client.GetAsync($"/api/reports/suite/{view}?{query}");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{view}: {(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private sealed record World(string Host, Guid OrgId, Guid Ulivo, Guid Darsena);

    private static DateTime Day(int year, int month, int day) => new(year, month, day, 0, 0, 0, DateTimeKind.Utc);

    private async Task<World> SeedYearAsync()
    {
        var host = $"auth0|report-{Guid.NewGuid():N}";
        await _factory.SeedOrgForOwnerAsync(host);
        var properties = new List<Property>();
        foreach (var (name, currency) in new[] { ("Casa Ulivo", "EUR"), ("Casa Darsena", "EUR"), ("Loft Franchi", "CHF") })
        {
            var seeded = await _factory.SeedPropertyAsync(host);
            await using var naming = _factory.Services.CreateAsyncScope();
            var context = naming.ServiceProvider.GetRequiredService<AppDbContext>();
            var property = await context.Properties.IgnoreQueryFilters().SingleAsync(p => p.Id == seeded.Id);
            property.Name = name;
            property.Currency = currency;
            property.City = "Lucca";
            property.MinNights = 3;
            property.CreatedAt = Day(2024, 1, 1);
            await context.SaveChangesAsync();
            properties.Add(property);
        }

        var (ulivo, loft) = (properties[0], properties[2]);
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var guest = new Guest { OrgId = ulivo.OrgId, FirstName = "Anna", LastName = "Verdi", Email = $"anna.{Guid.NewGuid():N}@example.com" };
        db.Guests.Add(guest);

        void Add(
            Property property, DateTime checkIn, DateTime checkOut, decimal price, BookingSource source, DateTime createdAt, decimal? commission = null,
            DateTime? cancelledAt = null, BookingCancellationReason? reason = null) => db.Bookings.Add(new Booking
            {
                PropertyId = property.Id,
                OrgId = property.OrgId,
                GuestId = guest.Id,
                CheckInDate = checkIn,
                CheckOutDate = checkOut,
                NumberOfGuests = 1,
                Status = cancelledAt is null ? BookingStatus.Confirmed : BookingStatus.Cancelled,
                Source = source,
                BasePrice = price,
                TotalPrice = price,
                OtaCommission = commission,
                CreatedAt = createdAt,
                UpdatedAt = createdAt,
                CancelledAt = cancelledAt,
                CancellationReason = reason,
            });

        Add(ulivo, Day(2026, 3, 1), Day(2026, 3, 5), 400m, BookingSource.BookingCom, Day(2026, 1, 10));
        Add(ulivo, Day(2026, 6, 1), Day(2026, 6, 4), 600m, BookingSource.Airbnb, Day(2026, 2, 10), commission: 90m);
        Add(ulivo, Day(2026, 7, 1), Day(2026, 7, 4), 0m, BookingSource.Agoda, Day(2026, 5, 10));
        Add(ulivo, Day(2026, 12, 30), Day(2027, 1, 4), 500m, BookingSource.Direct, Day(2026, 12, 12));
        Add(ulivo, Day(2025, 8, 1), Day(2025, 8, 9), 800m, BookingSource.Direct, Day(2025, 3, 1));
        Add(loft, Day(2026, 5, 1), Day(2026, 5, 4), 900m, BookingSource.Direct, Day(2026, 4, 1));
        Add(ulivo, Day(2026, 9, 1), Day(2026, 9, 3), 240m, BookingSource.Direct, Day(2026, 5, 1), cancelledAt: Day(2026, 12, 15));
        Add(ulivo, Day(2026, 2, 1), Day(2026, 2, 2), 350m, BookingSource.Direct, Day(2025, 10, 1), cancelledAt: Day(2025, 12, 30));
        Add(ulivo, Day(2026, 2, 10), Day(2026, 2, 11), 250m, BookingSource.Direct, Day(2025, 10, 1), cancelledAt: Day(2025, 12, 30));
        Add(ulivo, Day(2026, 2, 20), Day(2026, 2, 21), 90m, BookingSource.Direct, Day(2025, 12, 20), cancelledAt: Day(2025, 12, 31));
        Add(ulivo, Day(2026, 9, 5), Day(2026, 9, 7), 999m, BookingSource.Direct, Day(2026, 9, 1), cancelledAt: Day(2026, 9, 2),
            reason: BookingCancellationReason.OnSiteRequestDeclined);
        db.CalendarBlocks.AddRange(
            Block(ulivo, CalendarBlockSource.Manual, Day(2026, 10, 1), Day(2026, 10, 6)),
            Block(ulivo, CalendarBlockSource.ICalImport, Day(2027, 1, 6), Day(2027, 1, 7)),
            Block(ulivo, CalendarBlockSource.Manual, Day(2027, 1, 7), Day(2027, 1, 9)));
        await db.SaveChangesAsync();
        return new World(host, ulivo.OrgId, ulivo.Id, properties[1].Id);
    }

    private static CalendarBlock Block(Property property, CalendarBlockSource source, DateTime start, DateTime end) => new()
    {
        PropertyId = property.Id,
        OrgId = property.OrgId,
        Source = source,
        StartUtc = start,
        EndUtc = end,
    };

    public sealed class Factory : CasazenWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:ReportsSuite"] = "true" }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero)));
            });
        }
    }
}

public sealed class ReportSuiteFlagOffTests(CasazenWebApplicationFactory factory) : IClassFixture<CasazenWebApplicationFactory>
{
    [Theory]
    [InlineData("overview")]
    [InlineData("revenue")]
    [InlineData("occupancy")]
    [InlineData("channels")]
    public async Task Suite_FlagOff_IsNotThere(string view)
    {
        var hostId = $"auth0|report-{Guid.NewGuid():N}";
        await factory.SeedPropertyAsync(hostId);
        using var client = factory.CreateAuthenticatedClient(hostId, "PropertyOwner");

        using var response = await client.GetAsync($"/api/reports/suite/{view}?from=2026-01-01&to=2026-12-31");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
