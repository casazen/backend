using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests.Enums;
using Casazen.Core.Suppliers;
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

public sealed class ReportSuiteMoneyPostgresTests(ReportSuiteMoneyPostgresTests.Factory factory) : IClassFixture<ReportSuiteMoneyPostgresTests.Factory>
{
    private const string Year = "from=2026-01-01&to=2026-12-31";

    private static readonly string[] Views = ["margins", "collections", "guests", "operations", "owners", "files"];

    [PostgresFact]
    public async Task Margins_GiveRevenueCommissionsAndCosts_OneCurrencyAtATime()
    {
        var world = await SeedAsync();
        using var host = factory.CreateAuthenticatedClient(world.Host, "PropertyOwner");

        var euro = (await GetAsync(host, "margins", Year)).GetProperty("view");
        var francs = (await GetAsync(host, "margins", Year + "&currency=CHF")).GetProperty("view");

        var amounts = euro.GetProperty("total").GetProperty("amounts");
        Assert.Equal((600m, 90m, 150m), (
            amounts.GetProperty("revenue").GetDecimal(), amounts.GetProperty("channelCosts").GetDecimal(), amounts.GetProperty("serviceCosts").GetDecimal()));
        var cost = Assert.Single(euro.GetProperty("topCosts").EnumerateArray());
        Assert.Equal(("Casa Ulivo", 150m), (cost.GetProperty("propertyName").GetString(), cost.GetProperty("amount").GetDecimal()));
        Assert.Equal(900m, francs.GetProperty("total").GetProperty("amounts").GetProperty("revenue").GetDecimal());
        Assert.Equal(0m, francs.GetProperty("total").GetProperty("amounts").GetProperty("serviceCosts").GetDecimal());
    }

    [PostgresFact]
    public async Task Collections_CountTheDayOfPaymentAndKeepTheRefundsApart()
    {
        var world = await SeedAsync();
        using var host = factory.CreateAuthenticatedClient(world.Host, "PropertyOwner");

        var view = (await GetAsync(host, "collections", Year)).GetProperty("view");

        var total = view.GetProperty("total");
        Assert.Equal((350m, 1), (total.GetProperty("collected").GetDecimal(), total.GetProperty("paymentCount").GetInt32()));
        Assert.Equal((50m, 1), (total.GetProperty("refunded").GetDecimal(), total.GetProperty("refundCount").GetInt32()));
        // Paid on 14 June, the guest had left on the 4th.
        Assert.Equal(10m, total.GetProperty("averageDaysToCollect").GetDecimal());
        // The channel pays the host by bank transfer: what counts is that the guest paid the channel.
        Assert.Equal("Channel", Assert.Single(view.GetProperty("paidWith").EnumerateArray()).GetProperty("method").GetString());
    }

    [PostgresFact]
    public async Task Suite_AnotherHost_SeesNothingAndCannotAskForTheProperty()
    {
        var world = await SeedAsync();
        var stranger = $"auth0|report-{Guid.NewGuid():N}";
        await factory.SeedPropertyAsync(stranger, paidTier: PlanTier.Agency);
        using var client = factory.CreateAuthenticatedClient(stranger, "PropertyOwner");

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
    public async Task Suite_CollaboratorOfOneProperty_ReadsOnlyThatOneAndNoMoney()
    {
        var world = await SeedAsync();
        using var client = factory.CreateAuthenticatedClient(await CollaboratorAsync(world));

        var guests = await GetAsync(client, "guests", Year);
        var operations = await GetAsync(client, "operations", Year);

        Assert.DoesNotContain("Casa Ulivo", guests.GetRawText() + operations.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(world.Supplier, operations.GetRawText(), StringComparison.Ordinal);
        Assert.All(operations.GetProperty("view").GetProperty("doneByMonth").EnumerateArray(), m => Assert.Equal(0, m.GetProperty("byTeam").GetInt32()));
        Assert.True(guests.GetProperty("view").GetProperty("amountsHidden").GetBoolean());
        Assert.True(operations.GetProperty("view").GetProperty("amountsHidden").GetBoolean());
        using var hidden = await client.GetAsync($"/api/reports/suite/operations?{Year}&propertyId={world.Ulivo}");
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        foreach (var view in new[] { "margins", "collections", "owners", "files", "files/margins", "email" })
        {
            using var money = await client.GetAsync($"/api/reports/suite/{view}?{Year}");
            Assert.Equal(HttpStatusCode.Forbidden, money.StatusCode);
        }
    }

    [PostgresFact]
    public async Task Operations_CompareTheSuppliers()
    {
        var world = await SeedAsync();
        using var host = factory.CreateAuthenticatedClient(world.Host, "PropertyOwner");

        var view = (await GetAsync(host, "operations", Year)).GetProperty("view");

        var supplier = Assert.Single(view.GetProperty("suppliers").EnumerateArray());
        Assert.Equal((world.Supplier, 1, 1m, 45, 150m), (
            supplier.GetProperty("supplierName").GetString(), supplier.GetProperty("jobs").GetInt32(), supplier.GetProperty("onTimeRate").GetDecimal(),
            supplier.GetProperty("medianAnswerMinutes").GetInt32(), supplier.GetProperty("averageCost").GetDecimal()));
        var months = view.GetProperty("doneByMonth").EnumerateArray().ToList();
        Assert.Equal(12, months.Count);
        Assert.Equal((1, 0), (months[5].GetProperty("byTeam").GetInt32(), months[5].GetProperty("byCasaZen").GetInt32()));
    }

    [PostgresFact]
    public async Task MarginsFile_HasTheRowsOfTheView()
    {
        var world = await SeedAsync();
        using var host = factory.CreateAuthenticatedClient(world.Host, "PropertyOwner");

        using var csv = await host.GetAsync($"/api/reports/suite/files/margins?{Year}&format=csv");
        using var xlsx = await host.GetAsync($"/api/reports/suite/files/margins?{Year}&format=xlsx");
        using var pdf = await host.GetAsync($"/api/reports/suite/files/margins?{Year}&format=pdf");

        var text = Encoding.UTF8.GetString(await csv.Content.ReadAsByteArrayAsync());
        Assert.Contains("Casa Ulivo", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Loft Franchi", text, StringComparison.Ordinal);
        Assert.Equal((byte)'P', (await xlsx.Content.ReadAsByteArrayAsync())[0]);
        Assert.Equal(HttpStatusCode.BadRequest, pdf.StatusCode);
    }

    [PostgresFact]
    public async Task Email_IsOffUntilThePersonTurnsItOn_AndGoesOnlyToWhoMayReadTheMoney()
    {
        var world = await SeedAsync();
        var collaborator = await CollaboratorAsync(world);
        using var host = factory.CreateAuthenticatedClient(world.Host, "PropertyOwner");

        var before = await host.GetFromJsonAsync<JsonElement>("/api/reports/suite/email");
        using var refused = await PutAsync(host, collaborator);
        using var stranger = await PutAsync(host, "auth0|nobody");
        using var saved = await PutAsync(host, world.Host);
        var after = await host.GetFromJsonAsync<JsonElement>("/api/reports/suite/email");
        using var off = await host.DeleteAsync("/api/reports/suite/email");

        Assert.False(before.GetProperty("enabled").GetBoolean());
        Assert.DoesNotContain(collaborator, before.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Equal("report_email_not_allowed", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, stranger.StatusCode);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal((true, "2027-01-01"), (after.GetProperty("enabled").GetBoolean(), after.GetProperty("nextSendOn").GetString()));
        Assert.False((await off.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("enabled").GetBoolean());
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, string recipient) => client.PutAsJsonAsync(
        "/api/reports/suite/email", new { recipientUserId = recipient, frequency = "Monthly", overview = true, margins = true, collections = false });

    private static async Task<JsonElement> GetAsync(HttpClient client, string view, string query)
    {
        using var response = await client.GetAsync($"/api/reports/suite/{view}?{query}");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{view}: {(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private sealed record World(string Host, Guid OrgId, Guid Ulivo, Guid Darsena, string Supplier);

    private static DateTime Day(int month, int day, int hour = 0, int minute = 0) => new(2026, month, day, hour, minute, 0, DateTimeKind.Utc);

    private async Task<string> CollaboratorAsync(World world)
    {
        var collaborator = await OrgTeamHttp.AddMemberAsync(factory, world.OrgId, OrgRole.Collaborator, ["short-rent"]);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = world.OrgId, UserId = collaborator, PropertyId = world.Darsena });
        (await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == collaborator)).PropertyScope = PropertyScope.Selected;
        await db.SaveChangesAsync();
        return collaborator;
    }

    private async Task<World> SeedAsync()
    {
        var host = $"auth0|report-{Guid.NewGuid():N}";
        await factory.SeedOrgForOwnerAsync(host, PlanTier.Agency);
        var ids = new List<Guid>();
        foreach (var _ in Enumerable.Range(0, 3))
            ids.Add((await factory.SeedPropertyAsync(host, paidTier: PlanTier.Agency)).Id);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var properties = new List<Property>();
        foreach (var (id, name, currency) in new[] { (ids[0], "Casa Ulivo", "EUR"), (ids[1], "Casa Darsena", "EUR"), (ids[2], "Loft Franchi", "CHF") })
        {
            var property = await db.Properties.IgnoreQueryFilters().SingleAsync(p => p.Id == id);
            (property.Name, property.Currency, property.City, property.CreatedAt) = (name, currency, "Lucca", new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            properties.Add(property);
        }

        var (ulivo, loft) = (properties[0], properties[2]);
        var guest = new Guest { OrgId = ulivo.OrgId, FirstName = "Anna", LastName = "Verdi", Email = $"anna.{Guid.NewGuid():N}@example.com" };
        var supplier = new Casazen.Core.Entities.Org
        {
            Slug = $"supplier-{Guid.NewGuid():N}",
            Name = $"TEST Fornitore {Guid.NewGuid():N}",
            OrgType = OrgType.Supplier,
        };
        db.Guests.Add(guest);
        db.Orgs.Add(supplier);

        var stay = Stay(ulivo, guest, Day(6, 1), Day(6, 4), 600m, BookingSource.Airbnb, 90m);
        db.Bookings.AddRange(stay, Stay(loft, guest, Day(5, 1), Day(5, 4), 900m, BookingSource.Direct, null));
        var payment = new Payment
        {
            OrgId = ulivo.OrgId,
            BookingId = stay.Id,
            Amount = 400m,
            RefundedAmount = 50m,
            Currency = "EUR",
            Method = PaymentMethod.BankTransfer,
            Status = PaymentStatus.PartiallyRefunded,
            ProcessedAt = Day(6, 14, 10),
            CreatedAt = Day(6, 14, 10),
        };
        db.Payments.Add(payment);
        db.PaymentRefunds.Add(new PaymentRefund
        {
            OrgId = ulivo.OrgId,
            PaymentId = payment.Id,
            IdempotencyKey = $"refund-{payment.Id:N}",
            Amount = 50m,
            Status = PaymentRefundStatus.Succeeded,
            CompletedAt = Day(6, 20, 10),
        });
        db.ServiceRequests.Add(new ServiceRequest
        {
            OrgId = ulivo.OrgId,
            PropertyId = ulivo.Id,
            SupplierOrgId = supplier.Id,
            Category = ServiceCategories.Maintenance,
            Status = ServiceRequestStatus.Completato,
            Currency = "EUR",
            CreatedAt = Day(6, 9, 8),
            TakenAt = Day(6, 9, 8, 45),
            ScheduledStartUtc = Day(6, 10, 8),
            ScheduledEndUtc = Day(6, 10, 10),
            CompletedAt = Day(6, 10, 9, 30),
            FinalAmountCents = 15000,
        });
        db.InternalActivities.Add(new InternalActivity
        {
            OrgId = ulivo.OrgId,
            PropertyId = ulivo.Id,
            ActivityType = "Manutenzione",
            Status = InternalActivity.StatusCompleted,
            StaffUserId = host,
            ScheduledAt = Day(6, 12, 8),
            CreatedAt = Day(6, 11),
            CompletedAt = Day(6, 12, 10),
        });
        await db.SaveChangesAsync();
        return new World(host, ulivo.OrgId, ulivo.Id, properties[1].Id, supplier.Name);
    }

    private static Booking Stay(Property property, Guest guest, DateTime checkIn, DateTime checkOut, decimal price, BookingSource source, decimal? commission) => new()
    {
        PropertyId = property.Id,
        OrgId = property.OrgId,
        GuestId = guest.Id,
        CheckInDate = checkIn,
        CheckOutDate = checkOut,
        NumberOfGuests = 1,
        Status = BookingStatus.Confirmed,
        Source = source,
        BasePrice = price,
        TotalPrice = price,
        OtaCommission = commission,
        CreatedAt = Day(1, 10),
        UpdatedAt = Day(1, 10),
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

public sealed class ReportSuiteMoneyFlagOffTests(CasazenWebApplicationFactory factory) : IClassFixture<CasazenWebApplicationFactory>
{
    [Theory]
    [InlineData("margins")]
    [InlineData("collections")]
    [InlineData("guests")]
    [InlineData("operations")]
    [InlineData("owners")]
    [InlineData("files")]
    [InlineData("files/margins")]
    [InlineData("email")]
    public async Task Suite_FlagOff_IsNotThere(string view)
    {
        var hostId = $"auth0|report-{Guid.NewGuid():N}";
        await factory.SeedPropertyAsync(hostId);
        using var client = factory.CreateAuthenticatedClient(hostId, "PropertyOwner");

        using var response = await client.GetAsync($"/api/reports/suite/{view}?from=2026-01-01&to=2026-12-31");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
