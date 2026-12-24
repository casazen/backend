using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Ross1000;
using Casazen.Tests.Integration.Postgres;
using Casazen.Web.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class ComplianceWorkbenchFactory : OctorateOnboardingOpenFactory
{
    public readonly Ross1000SubmissionFactory.TestTransport Transport = new();
    public DateOnly? RouteFrom;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Features:ComplianceWorkbench"] = "true" }));
        builder.ConfigureServices(services =>
        {
            services.AddRoss1000Direct();
            services.RemoveAll<IRoss1000DirectRoute>();
            var route = new Mock<IRoss1000DirectRoute>();
            route.Setup(x => x.EffectiveFromAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => RouteFrom);
            services.AddSingleton(route.Object);
            services.AddScoped(sp => new Ross1000DayService(sp.GetRequiredService<AppDbContext>(), route.Object,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Ross1000:Enabled"] = "true" }).Build(),
                new Ross1000Client(new HttpClient(Transport, disposeHandler: false)), new TenthOfMay(),
                Mock.Of<IHostEnvironment>(e => e.EnvironmentName == Environments.Production)));
        });
    }

    private sealed class TenthOfMay : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 5, 10, 10, 0, 0, TimeSpan.Zero);
    }
}

public sealed class ComplianceWorkbenchPostgresTests(ComplianceWorkbenchFactory factory, CasazenWebApplicationFactory flagOff)
    : IClassFixture<ComplianceWorkbenchFactory>, IClassFixture<CasazenWebApplicationFactory>
{
    private const string Role = "PropertyOwner";

    [PostgresFact]
    public async Task Month_ShowsEachDay_TakesItsRooms_SendsOnlyWhatWasConfirmed()
    {
        factory.RouteFrom = null;
        var (owner, property) = await SeedComoAsync();
        await AddStayAsync(property, new(2026, 5, 4), new(2026, 5, 6), registered: true);
        using var client = factory.CreateAuthenticatedClient(owner, Role);
        var path = $"/api/properties/{property.Id}/ross1000";

        var before = await client.GetFromJsonAsync<Ross1000Month>($"{path}/months/2026-05");
        Assert.False(before!.Configured);
        Assert.Empty(before.Days);

        await SetCredentialsAsync(client, property.Id);
        factory.RouteFrom = new DateOnly(2026, 5, 1);
        var month = await client.GetFromJsonAsync<Ross1000Month>($"{path}/months/2026-05");
        Assert.True(month!.CanSend);
        Assert.Equal(10, month.Days.Count);
        Assert.Equal("open", month.Days[^1].State);
        var arrival = month.Days[3];
        Assert.Equal((1, 0, 1, "ready"), (arrival.Arrivals, arrival.Departures, arrival.Present, arrival.State));
        Assert.Equal((0, 1, 0), (month.Days[5].Arrivals, month.Days[5].Departures, month.Days[5].Present));
        Assert.Equal(0, month.Days[0].Capacity!.OccupiedRooms);
        Assert.False(arrival.CapacityConfirmed);

        var rooms = new Ross1000Capacity(true, 1, 4, 8);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"{path}/2026-05-04/capacity", rooms with { OccupiedRooms = 5 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"{path}/2026-05-11/capacity", rooms)).StatusCode);
        (await client.PutAsJsonAsync($"{path}/2026-05-04/capacity", rooms)).EnsureSuccessStatusCode();
        arrival = (await client.GetFromJsonAsync<Ross1000Month>($"{path}/months/2026-05"))!.Days[3];
        Assert.Equal((rooms, true), (arrival.Capacity, arrival.CapacityConfirmed));

        // The hash of the month is the one the single-day send asks for.
        var empty = month.Days[0];
        (await client.PostAsJsonAsync($"{path}/2026-05-01/send", new { empty.Capacity, empty.Hash })).EnsureSuccessStatusCode();
        var sent = (await client.GetFromJsonAsync<Ross1000Month>($"{path}/months/2026-05"))!.Days[0];
        Assert.Equal(("accepted", true, empty.Capacity), (sent.State, sent.CapacityConfirmed, sent.Capacity));

        (await client.PutAsJsonAsync($"{path}/2026-05-01/capacity", rooms with { OccupiedRooms = 0 })).EnsureSuccessStatusCode();
        Assert.Equal("correction", (await client.GetFromJsonAsync<Ross1000Month>($"{path}/months/2026-05"))!.Days[0].State);
    }

    [PostgresFact]
    public async Task File_HasEveryClosedDayInOrder_AndStopsWhenOneCannotBePrepared()
    {
        factory.RouteFrom = null;
        var (owner, property) = await SeedComoAsync();
        await AddStayAsync(property, new(2026, 5, 4), new(2026, 5, 6), registered: true);
        using var client = factory.CreateAuthenticatedClient(owner, Role);
        await SetCredentialsAsync(client, property.Id);
        var path = $"/api/properties/{property.Id}/ross1000/months";

        var month = await client.GetFromJsonAsync<Ross1000Month>($"{path}/2026-05");
        Assert.False(month!.CanSend);
        Assert.Equal("preview_only", month.Days[3].State);

        var file = await client.GetAsync($"{path}/2026-05/file");
        file.EnsureSuccessStatusCode();
        var xml = XDocument.Parse(await file.Content.ReadAsStringAsync());
        Assert.Equal("movimenti", xml.Root!.Name.LocalName);
        Assert.Equal(["codice", "prodotto"], xml.Root.Elements().Take(2).Select(e => e.Name.LocalName));
        Assert.Equal(Enumerable.Range(1, 9).Select(d => $"2026050{d}"), xml.Root.Elements("movimento").Select(m => m.Element("data")!.Value));
        Assert.Single(xml.Descendants("arrivi"));
        Assert.DoesNotContain("TestSurname", xml.ToString(), StringComparison.Ordinal);

        await AddStayAsync(property, new(2026, 5, 8), new(2026, 5, 9), registered: false);
        var refused = await client.GetAsync($"{path}/2026-05/file");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("file_days_incomplete", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var problem = (await client.GetFromJsonAsync<Ross1000Month>($"{path}/2026-05"))!.Days[7];
        Assert.Equal(("problem", "guest_count_incomplete"), (problem.State, problem.Problem));

        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync($"{path}/2026-06")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"{path}/2026-13")).StatusCode);
    }

    [PostgresFact]
    public async Task Obligations_OneRowPerProperty_OnlyOfTheCaller()
    {
        factory.RouteFrom = null;
        var (owner, property) = await SeedComoAsync();
        var (stranger, _) = await SeedComoAsync();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Properties.IgnoreQueryFilters().Where(p => p.Id == property.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.CinCode, "IT-013-TEST"));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Ross1000Days" ("OrgId","PropertyId","Day","Hash","State","RecordKeys")
                VALUES ({property.OrgId},{property.Id},{new DateOnly(2026, 5, 2)},'test','credentials_rejected','')
                """);
        }

        using var client = factory.CreateAuthenticatedClient(owner, Role);
        var rows = await client.GetFromJsonAsync<JsonElement>("/api/compliance/properties");
        var row = Assert.Single(rows.EnumerateArray());
        Assert.Equal(property.Id, row.GetProperty("propertyId").GetGuid());
        Assert.Equal("Italy", row.GetProperty("area").GetString());
        Assert.Equal("Invalid", row.GetProperty("cinStatus").GetString());
        Assert.Equal("NothingDue", row.GetProperty("touristTax").GetProperty("state").GetString());
        Assert.Equal(("Problem", "credentials_refused"),
            (row.GetProperty("istat").GetProperty("state").GetString(), row.GetProperty("istat").GetProperty("reason").GetString()));

        await SetCredentialsAsync(client, property.Id);
        rows = await client.GetFromJsonAsync<JsonElement>("/api/compliance/properties");
        Assert.Equal("NothingDue", rows[0].GetProperty("istat").GetProperty("state").GetString());

        using var other = factory.CreateAuthenticatedClient(stranger, Role);
        Assert.DoesNotContain(property.Id.ToString(), await other.GetStringAsync("/api/compliance/properties"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/properties/{property.Id}/ross1000/months/2026-05")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.PutAsJsonAsync($"/api/properties/{property.Id}/ross1000/2026-05-04/capacity", new Ross1000Capacity(true, 1, 1, 1))).StatusCode);
    }

    [PostgresFact]
    public async Task Register_ListsTheArrivalsOfThePeriod_WithoutDocuments()
    {
        var (owner, property) = await SeedComoAsync();
        var arrival = DateOnly.FromDateTime(TimeProvider.System.TodayInRome()).AddDays(-1);
        var (first, last, next) = (arrival.AddDays(-3), arrival.AddDays(3), arrival.AddDays(30));
        await AddStayAsync(property, arrival, arrival.AddDays(5), registered: true);
        using var client = factory.CreateAuthenticatedClient(owner, Role);

        var file = await client.GetAsync($"/api/alloggiati/register/export?from={first:yyyy-MM-dd}&to={last:yyyy-MM-dd}");
        file.EnsureSuccessStatusCode();
        var lines = Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.DoesNotContain("AlloggiatiRegister", lines[0], StringComparison.Ordinal);
        Assert.Contains(arrival.ToString("yyyy-MM-dd"), lines[1], StringComparison.Ordinal);
        Assert.DoesNotContain("AlloggiatiRegister", lines[1], StringComparison.Ordinal);
        Assert.DoesNotContain("TEST-DOC", lines[1], StringComparison.Ordinal);

        file = await client.GetAsync($"/api/alloggiati/register/export?from={last:yyyy-MM-dd}&to={next:yyyy-MM-dd}");
        Assert.Single(Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/alloggiati/register/export")).StatusCode);

        var summary = Assert.Single((await client.GetFromJsonAsync<JsonElement>("/api/alloggiati/summary")).EnumerateArray());
        Assert.Equal((property.Id, 1, false),
            (summary.GetProperty("propertyId").GetGuid(), summary.GetProperty("guestCount").GetInt32(), summary.GetProperty("readyToSend").GetBoolean()));
        Assert.Matches("^[A-Z0-9]{5}-[A-Z0-9]{5}$", summary.GetProperty("bookingCode").GetString()!);
    }

    [PostgresFact]
    public async Task FlagOff_EveryNewEndpointAnswers404()
    {
        var owner = "workbench-off-" + Guid.NewGuid().ToString("N");
        var property = await flagOff.SeedPropertyAsync(owner);
        using var client = flagOff.CreateAuthenticatedClient(owner, Role);
        foreach (var path in new[]
        {
            "/api/compliance/properties", "/api/alloggiati/register/export?from=2026-05-01&to=2026-05-31",
            $"/api/properties/{property.Id}/ross1000/months/2026-05", $"/api/properties/{property.Id}/ross1000/months/2026-05/file",
        })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
    }

    private async Task<(string Owner, Property Property)> SeedComoAsync()
    {
        var owner = "workbench-" + Guid.NewGuid().ToString("N");
        var property = await factory.SeedPropertyAsync(owner);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Properties.IgnoreQueryFilters().Where(p => p.Id == property.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ComuneIstatCode, "013075").SetProperty(p => p.Country, "IT"));
        return (owner, property);
    }

    private static async Task SetCredentialsAsync(HttpClient client, Guid propertyId) =>
        (await client.PutAsJsonAsync($"/api/properties/{propertyId}/istat-credentials",
            new { username = "sandbox", password = "fictional", structureCode = "test" })).EnsureSuccessStatusCode();

    private async Task AddStayAsync(Property property, DateOnly arrival, DateOnly departure, bool registered)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var guest = new Guest { OrgId = property.OrgId, FirstName = "Sofia", LastName = "TestSurname", Email = $"{Guid.NewGuid():N}@example.com" };
        var booking = new Booking
        {
            OrgId = property.OrgId,
            PropertyId = property.Id,
            Guest = guest,
            ExternalId = Guid.NewGuid().ToString("N"),
            CheckInDate = arrival.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            CheckOutDate = departure.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            ArrivedAt = arrival.ToDateTime(new TimeOnly(14, 0), DateTimeKind.Utc),
            CheckedOutAt = departure.ToDateTime(new TimeOnly(8, 0), DateTimeKind.Utc),
            Status = BookingStatus.CheckedOut,
            NumberOfGuests = 1,
        };
        if (registered)
        {
            booking.StayGuests.Add(new StayGuest
            {
                OrgId = property.OrgId,
                Type = StayGuestType.SingleGuest,
                FirstName = "Sofia",
                LastName = "TestSurname",
                DateOfBirth = new DateTime(1990, 2, 4, 0, 0, 0, DateTimeKind.Utc),
                Gender = Gender.Female,
                CitizenshipCode = "100000100",
                ResidenceInItaly = true,
                ResidenceComuneCode = "403015146",
                DocumentNumber = "TEST-DOC",
            });
        }

        db.Add(booking);
        await db.SaveChangesAsync();
    }
}
