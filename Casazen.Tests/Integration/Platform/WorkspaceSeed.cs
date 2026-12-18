using Casazen.Core.Entities;
using Casazen.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Tests.Integration;

public static class WorkspaceSeed
{
    public static async Task<Booking> SeedBookingAsync(
        this CasazenWebApplicationFactory factory, Property property, DateTime checkInUtc, Action<Booking>? configure = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var guest = new Guest
        {
            OrgId = property.OrgId,
            FirstName = "Anna",
            LastName = "Verdi",
            Email = $"workspace-{Guid.NewGuid():N}@example.com",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var booking = new Booking
        {
            PropertyId = property.Id,
            OrgId = property.OrgId,
            GuestId = guest.Id,
            CheckInDate = checkInUtc.Date,
            CheckOutDate = checkInUtc.Date.AddDays(3),
            NumberOfGuests = 2,
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Manual,
            BasePrice = 300m,
            CleaningFee = 50m,
            TotalPrice = 350m,
            CreatedAt = now,
            UpdatedAt = now,
        };
        configure?.Invoke(booking);
        db.AddRange(guest, booking);
        await db.SaveChangesAsync();
        return booking;
    }

    public static async Task WithDbAsync(this CasazenWebApplicationFactory factory, Func<AppDbContext, Task> action)
    {
        using var scope = factory.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
