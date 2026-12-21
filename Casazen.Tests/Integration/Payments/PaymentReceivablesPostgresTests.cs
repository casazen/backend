using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Utilities;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class PaymentReceivablesFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:PaymentReceivables"] = "true",
        }));
    }
}

public class PaymentReceivablesPostgresTests(PaymentReceivablesFactory factory) : IClassFixture<PaymentReceivablesFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";
    private const string Url = "/api/payments/receivables";

    [PostgresFact]
    public async Task List_SplitsEachCurrency_ShowsTheOverdue_AndStaysInTheOrg()
    {
        var hostId = $"auth0|receivables-{Guid.NewGuid():N}";
        var otherId = $"auth0|receivables-other-{Guid.NewGuid():N}";
        var euro = await factory.SeedPropertyAsync(hostId);
        var franc = await factory.SeedPropertyAsync(hostId);
        await factory.WithDbAsync(async db =>
        {
            (await db.Properties.FindAsync(franc.Id))!.Currency = "CHF";
            await db.SaveChangesAsync();
        });
        var foreign = await factory.SeedPropertyAsync(otherId);
        var today = RomeCalendar.TodayAt(DateTimeOffset.UtcNow);
        var arrived = await factory.SeedBookingAsync(euro, today.AddDays(-2));
        await factory.SeedBookingAsync(euro, today.AddDays(3));
        await factory.SeedBookingAsync(franc, today.AddDays(20));
        await factory.SeedBookingAsync(foreign, today.AddDays(3));
        await factory.SeedBookingAsync(euro, today.AddDays(5), b => b.Status = BookingStatus.Cancelled);
        await PayAsync(arrived, 100m);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var page = await host.GetFromJsonAsync<JsonElement>(Url);

        Assert.Equal(3, page.GetProperty("totalCount").GetInt32());
        var items = page.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["overdue", "due_soon", "upcoming"], items.Select(i => i.GetProperty("status").GetString()));
        Assert.All(items, i => Assert.Equal("guest", i.GetProperty("payer").GetString()));
        Assert.Equal(250m, items[0].GetProperty("amount").GetDecimal());
        Assert.Equal(arrived.Id, items[0].GetProperty("bookingId").GetGuid());
        var totals = page.GetProperty("totals").EnumerateArray().ToList();
        Assert.Equal(["CHF", "EUR"], totals.Select(t => t.GetProperty("currency").GetString()));
        Assert.Equal(350m, totals[0].GetProperty("amount").GetDecimal());
        Assert.Equal(0m, totals[0].GetProperty("overdueAmount").GetDecimal());
        Assert.Equal(600m, totals[1].GetProperty("amount").GetDecimal());
        Assert.Equal(250m, totals[1].GetProperty("overdueAmount").GetDecimal());
        Assert.Equal(1, totals[1].GetProperty("overdueCount").GetInt32());

        var counts = page.GetProperty("counts");
        Assert.Equal(3, counts.GetProperty("all").GetInt32());
        Assert.Equal(1, counts.GetProperty("overdue").GetInt32());
        Assert.Equal(1, counts.GetProperty("due_soon").GetInt32());
        Assert.Equal(3, counts.GetProperty("from_guest").GetInt32());
        Assert.Equal(0, counts.GetProperty("from_channel").GetInt32());
        Assert.Equal(0, counts.GetProperty("link_sent").GetInt32());

        var overdue = await host.GetFromJsonAsync<JsonElement>($"{Url}?filter=overdue");
        Assert.Equal(1, overdue.GetProperty("totalCount").GetInt32());
        Assert.Equal(3, overdue.GetProperty("counts").GetProperty("all").GetInt32());
        Assert.Equal(1, overdue.GetProperty("counts").GetProperty("due_soon").GetInt32());

        var onlyFranc = await host.GetFromJsonAsync<JsonElement>($"{Url}?propertyId={franc.Id}");
        Assert.Equal("CHF", Assert.Single(onlyFranc.GetProperty("items").EnumerateArray()).GetProperty("currency").GetString());
        Assert.Equal(1, onlyFranc.GetProperty("counts").GetProperty("all").GetInt32());
        Assert.Equal(0, onlyFranc.GetProperty("counts").GetProperty("overdue").GetInt32());
    }

    [PostgresFact]
    public async Task List_AnotherOrgsProperty_Is404_AndAnUnknownFilterIs400()
    {
        var hostId = $"auth0|receivables-iso-{Guid.NewGuid():N}";
        var foreign = await factory.SeedPropertyAsync($"auth0|receivables-iso-other-{Guid.NewGuid():N}");
        await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        using var other = await host.GetAsync($"{Url}?propertyId={foreign.Id}");
        using var invalid = await host.GetAsync($"{Url}?filter=late");

        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var problem = await invalid.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("payment_receivables_invalid_filter", problem.GetProperty("code").GetString());
    }

    private Task PayAsync(Booking booking, decimal amount) =>
        factory.WithDbAsync(async db =>
        {
            db.Payments.Add(new Payment
            {
                BookingId = booking.Id,
                OrgId = booking.OrgId,
                Amount = amount,
                Status = PaymentStatus.Completed,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        });
}

public class PaymentReceivablesFlagOffPostgresTests(CasazenWebApplicationFactory factory) : IClassFixture<CasazenWebApplicationFactory>
{
    [PostgresFact]
    public async Task List_FlagOff_Is404()
    {
        var hostId = $"auth0|receivables-off-{Guid.NewGuid():N}";
        await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, "PropertyOwner,PropertyManager");

        using var response = await host.GetAsync("/api/payments/receivables");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
