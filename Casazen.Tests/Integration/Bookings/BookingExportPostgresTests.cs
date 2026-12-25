using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Bookings;

/// <summary>The file of the bookings page holds what the page shows to that person with those filters: no booking more, none less.</summary>
public sealed class BookingExportPostgresTests(CasazenWebApplicationFactory factory) : IClassFixture<CasazenWebApplicationFactory>
{
    private const string Owner = "PropertyOwner";
    private const string Manager = "PropertyOwner,PropertyManager";
    private static readonly DateOnly First = new(DateTime.UtcNow.Year + 1, 6, 1);

    [PostgresFact]
    public async Task Export_HoldsTheSameBookingsAsThePage_ForEveryFilterAndPerson()
    {
        var ownerId = $"auth0|export-{Guid.NewGuid():N}";
        var orgId = (await factory.SeedOrgForOwnerAsync(ownerId)).Id;
        var colleagueId = await ColleagueAsync(orgId);
        var managerId = await ColleagueAsync(orgId);
        var (sea, lake) = (await HouseAsync(orgId, ownerId, "Casa Mare"), await HouseAsync(orgId, colleagueId, "Casa Lago"));
        foreach (var (house, day, source, status) in new[]
                 {
                     (sea, 0, BookingSource.Direct, BookingStatus.Confirmed), (sea, 7, BookingSource.Airbnb, BookingStatus.Confirmed), (sea, 14, BookingSource.Manual, BookingStatus.Cancelled),
                     (lake, 0, BookingSource.BookingCom, BookingStatus.Confirmed), (lake, 30, BookingSource.Direct, BookingStatus.Confirmed),
                 })
        {
            await StayAsync(house, day, source, status);
        }

        var week = string.Create(CultureInfo.InvariantCulture, $"arrivalFrom={First:yyyy-MM-dd}&arrivalTo={First.AddDays(7):yyyy-MM-dd}");
        foreach (var filters in new[] { "", week, $"propertyId={sea.Id}", "channel=airbnb", $"{week}&channel=direct", "sort=checkIn:desc", "q=Verdi" })
        {
            using var manager = factory.CreateAuthenticatedClient(managerId, Manager);
            using var owner = factory.CreateAuthenticatedClient(ownerId, Owner);
            var all = await SameAsPageAsync(manager, filters);
            var own = await SameAsPageAsync(owner, filters);
            Assert.DoesNotContain(own, line => line.Contains("Casa Lago", StringComparison.Ordinal));
            Assert.True(own.Count <= all.Count);
        }
    }

    [PostgresFact]
    public async Task Export_OfAHouseThePersonCannotSee_IsRefused()
    {
        var ownerId = $"auth0|export-{Guid.NewGuid():N}";
        var orgId = (await factory.SeedOrgForOwnerAsync(ownerId)).Id;
        var theirs = await HouseAsync(orgId, await ColleagueAsync(orgId), "Casa Lago");
        var otherId = $"auth0|export-{Guid.NewGuid():N}";
        var elsewhere = await HouseAsync((await factory.SeedOrgForOwnerAsync(otherId)).Id, otherId, "Casa Altrui");
        using var owner = factory.CreateAuthenticatedClient(ownerId, Owner);

        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync($"/api/bookings/export?propertyId={theirs.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/api/bookings/export?propertyId={elsewhere.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync("/api/bookings/export?channel=nessuno")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/bookings/export")).StatusCode);
    }

    // A name that starts like a formula would run in the spreadsheet of who opens the file.
    [PostgresFact]
    public async Task Export_WritesReadableCells_AndNoFormula()
    {
        var ownerId = $"auth0|export-{Guid.NewGuid():N}";
        var house = await HouseAsync((await factory.SeedOrgForOwnerAsync(ownerId)).Id, ownerId, "Casa Mare");
        await StayAsync(house, 0, BookingSource.BookingCom, BookingStatus.Confirmed, "=HYPERLINK(1)");
        using var owner = factory.CreateAuthenticatedClient(ownerId, Owner);

        using var response = await owner.GetAsync("/api/bookings/export");
        var lines = await LinesAsync(response);

        Assert.StartsWith("prenotazioni-", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'), StringComparison.Ordinal);
        Assert.StartsWith("Codice;Casa;Ospite;Email dell’ospite;Arrivo;Partenza;Notti;Ospiti;Canale;Stato;Totale;Valuta", lines[0], StringComparison.Ordinal);
        var row = Assert.Single(lines.Skip(1));
        Assert.Contains("Booking.com;Confermata;300,00;EUR", row, StringComparison.Ordinal);
        Assert.DoesNotContain(";=HYPERLINK", row, StringComparison.Ordinal);
    }

    private static async Task<List<string>> SameAsPageAsync(HttpClient client, string filters)
    {
        var page = await client.GetFromJsonAsync<JsonElement>($"/api/bookings/search?pageSize=100&{filters}");
        var shown = page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("bookingCode").GetString()).ToList();

        using var response = await client.GetAsync($"/api/bookings/export?{filters}");
        var lines = (await LinesAsync(response)).Skip(1).ToList();

        Assert.Equal(shown, lines.Select(line => line.Split(';')[0]));
        return lines;
    }

    private static async Task<List<string>> LinesAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        return [.. Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync()).TrimStart('\uFEFF').Split("\r\n", StringSplitOptions.RemoveEmptyEntries)];
    }

    private async Task<Property> HouseAsync(Guid orgId, string ownerId, string name)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var house = new Property
        {
            OwnerId = ownerId,
            OrgId = orgId,
            Name = name,
            Address = $"Via di Prova {Guid.NewGuid():N}",
            City = "Roma",
            PostalCode = "00100",
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 4,
            NightlyRate = 100m,
            IsActive = true,
        };
        db.Properties.Add(house);
        await db.SaveChangesAsync();
        return house;
    }

    private async Task StayAsync(Property house, int day, BookingSource source, BookingStatus status, string firstName = "Anna")
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var arrival = First.AddDays(day).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var guest = new Guest { OrgId = house.OrgId, FirstName = firstName, LastName = "Verdi", Email = $"{Guid.NewGuid():N}@example.com" };
        db.AddRange(guest, new Booking
        {
            PropertyId = house.Id,
            OrgId = house.OrgId,
            GuestId = guest.Id,
            CheckInDate = arrival,
            CheckOutDate = arrival.AddDays(3),
            NumberOfGuests = 2,
            Status = status,
            Source = source,
            BasePrice = 300m,
            TotalPrice = 300m,
        });
        await db.SaveChangesAsync();
    }

    private async Task<string> ColleagueAsync(Guid orgId)
    {
        var userId = $"auth0|export-{Guid.NewGuid():N}";
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = new User { Id = userId, Email = $"{Guid.NewGuid():N}@example.com", FirstName = "Collega", LastName = "Host", OrgId = orgId, IsActive = true };
        db.Users.Add(user);
        await HostOnboardingSeed.MarkOnboardedAsync(db, user, orgId, scope.ServiceProvider.GetRequiredService<ILegalDocumentService>());
        await db.SaveChangesAsync();
        return userId;
    }
}
