using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Tests.Integration;

public class OrgSettingsPanelsFactory : WorkspaceFeaturesFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:AgencyTier"] = "true",
            ["Features:PropertyGeneralDetails"] = "true",
            ["Features:PropertyStartingValues"] = "true",
            ["Features:BookingLabels"] = "true",
            ["Features:OwnerPortalVisibility"] = "true",
            ["Features:OwnerPortalLayout"] = "true",
            ["Features:FiscalDocumentIssuance"] = "true",
            ["Features:TaxReportingExports"] = "true",
            ["Features:OwnerMonthlyStatement"] = "true",
        }));
    }

    public async Task SeedMemberAsync(Guid orgId, string userId)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = new User
        {
            Id = userId,
            Email = $"{Guid.NewGuid():N}@example.com",
            FirstName = "Collega",
            LastName = "Test",
            OrgId = orgId,
            Role = UserRole.PropertyOwner,
            IsActive = true,
        };
        db.Users.Add(user);
        await HostOnboardingSeed.MarkOnboardedAsync(db, user, orgId, scope.ServiceProvider.GetRequiredService<ILegalDocumentService>());
        await db.SaveChangesAsync();
    }

    public async Task<Booking> SeedStayAsync(Property property, DateTime checkIn, int nights = 3, decimal total = 300m)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var guest = new Guest
        {
            OrgId = property.OrgId,
            FirstName = "Anna",
            LastName = "Test",
            Email = $"{Guid.NewGuid():N}@example.com",
            PhoneNumber = "+390000000000",
        };
        var booking = new Booking
        {
            OrgId = property.OrgId,
            PropertyId = property.Id,
            GuestId = guest.Id,
            CheckInDate = DateTime.SpecifyKind(checkIn.Date, DateTimeKind.Utc),
            CheckOutDate = DateTime.SpecifyKind(checkIn.Date.AddDays(nights), DateTimeKind.Utc),
            NumberOfGuests = 2,
            Source = BookingSource.Direct,
            Status = BookingStatus.Confirmed,
            BasePrice = total,
            TotalPrice = total,
        };
        db.Guests.Add(guest);
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        return booking;
    }

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();
}
