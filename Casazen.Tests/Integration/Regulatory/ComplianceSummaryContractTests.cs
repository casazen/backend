using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Unit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Casazen.Tests.Integration;

public class ComplianceSummaryContractTests : IClassFixture<CasazenWebApplicationFactory>
{
    private const string HostRole = "PropertyOwner";
    private readonly CasazenWebApplicationFactory _factory;

    public ComplianceSummaryContractTests(CasazenWebApplicationFactory factory) => _factory = factory;

    private static readonly FixedTimeProvider Clock = new(new DateTimeOffset(2026, 9, 24, 22, 30, 0, TimeSpan.Zero));

    private static readonly DateTime Today = new(2026, 9, 25, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task GetSummary_EveryItem_ReturnsActionByNameAndTargetIdWithoutRouteLink()
    {
        Assert.Equal(Today, Clock.TodayInRome());
        var hostId = $"auth0|co04-{Guid.NewGuid():N}";
        var property = await _factory.SeedPropertyAsync(hostId);
        await SeedManualDepartureAsync(property.OrgId);
        var departing = await SeedStayAsync(property, Today.AddDays(-2), Today, alloggiati: null);
        var rejected = await SeedStayAsync(property, Today.AddDays(-1), Today.AddDays(2), AlloggiatiWebStatus.Rifiutato);
        await SetShortCodeAsync(property.Id, "MC1");
        await using var app = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
        }));
        using var host = CreateHostClient(app, hostId);

        var summary = await host.GetFromJsonAsync<JsonElement>("/api/compliance/summary");

        AssertItem(summary, "propertiesPending", property.Id, "ActivateProperty", "propertyId");
        AssertItem(summary, "guestCheckInsIncomplete", departing, "CompleteGuestCheckIn", "bookingId");
        AssertItem(summary, "checkoutsDue", departing, "CheckOut", "bookingId");
        AssertItem(summary, "alloggiatiManualRequired", departing, "SendAlloggiati", "bookingId");
        AssertItem(summary, "alloggiatiFailures", rejected, "ResolveAlloggiatiFailure", "bookingId");
        AssertPlace(summary, "alloggiatiFailures", rejected, property.Name, "MC1");
        AssertPlace(summary, "propertiesPending", property.Id, property.Name, "MC1");

        Assert.Equal(0, summary.GetProperty("swissNotifications").GetProperty("count").GetInt32());
        Assert.Empty(summary.GetProperty("swissNotifications").GetProperty("items").EnumerateArray());
        foreach (var section in summary.EnumerateObject())
        {
            foreach (var item in section.Value.GetProperty("items").EnumerateArray())
                Assert.False(item.TryGetProperty("routeLink", out _), $"{section.Name}: routeLink is gone (A5-09)");
        }
    }

    private static HttpClient CreateHostClient(WebApplicationFactory<Program> app, string hostId)
    {
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(TestAuthHandler.SchemeName, "test");
        client.DefaultRequestHeaders.Add("X-Test-User", hostId);
        client.DefaultRequestHeaders.Add("X-Test-Roles", HostRole);
        return client;
    }

    private static void AssertItem(JsonElement summary, string section, Guid targetId, string action, string targetProperty)
    {
        var item = summary.GetProperty(section).GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("id").GetGuid() == targetId);
        Assert.Equal(action, item.GetProperty("action").GetString());
        Assert.Equal(targetId, item.GetProperty(targetProperty).GetGuid());
        var otherTarget = targetProperty == "propertyId" ? "bookingId" : "propertyId";
        Assert.Equal(JsonValueKind.Null, item.GetProperty(otherTarget).ValueKind);
    }

    private static void AssertPlace(JsonElement summary, string section, Guid targetId, string name, string shortCode)
    {
        var item = summary.GetProperty(section).GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("id").GetGuid() == targetId);
        Assert.Equal(name, item.GetProperty("propertyName").GetString());
        Assert.Equal(shortCode, item.GetProperty("propertyShortCode").GetString());
    }

    private async Task SetShortCodeAsync(Guid propertyId, string shortCode)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var property = await db.Properties.FindAsync(propertyId);
        property!.ShortCode = shortCode;
        await db.SaveChangesAsync();
    }

    private async Task SeedManualDepartureAsync(Guid orgId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.BookingFlowSettings.Add(new BookingFlowSettings { OrgId = orgId, CheckInLinkDaysBefore = 3, DepartureMode = BookingFlowMode.Manual });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedStayAsync(Property property, DateTime checkIn, DateTime checkOut, AlloggiatiWebStatus? alloggiati)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var guest = new Guest
        {
            OrgId = property.OrgId,
            FirstName = "Anna",
            LastName = "Verdi",
            Email = $"anna.{Guid.NewGuid():N}@example.com",
        };
        var booking = new Booking
        {
            PropertyId = property.Id,
            OrgId = property.OrgId,
            GuestId = guest.Id,
            CheckInDate = checkIn,
            CheckOutDate = checkOut,
            NumberOfGuests = 1,
            Status = BookingStatus.CheckedIn,
            Source = BookingSource.Manual,
            BasePrice = 300m,
            TotalPrice = 300m,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.AddRange(guest, booking);
        if (alloggiati is { } status)
        {
            db.AlloggiatiWebReports.Add(new AlloggiatiWebReport
            {
                BookingId = booking.Id,
                GuestId = guest.Id,
                OrgId = property.OrgId,
                Status = status,
            });
        }

        await db.SaveChangesAsync();
        return booking.Id;
    }
}
