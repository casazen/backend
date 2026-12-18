using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Integration;

public class PublicCheckInAccessCodeIntegrationTests(CheckInIdentityFactory factory) : IClassFixture<CheckInIdentityFactory>
{
    [PostgresFact]
    public async Task RevealAccessCode_EachCompletedCheckInGetsTheVerifiedCodeOfItsOwnStay_AndNothingBefore()
    {
        var mine = await SeedStayAsync("1111#");
        var other = await SeedStayAsync("2222#");
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(PathOf(mine.Token), null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(PathOf("not-a-link"), null)).StatusCode);

        await CompleteAsync(mine.SessionId);
        await CompleteAsync(other.SessionId);
        var notVerified = await client.PostAsync(PathOf(mine.Token), null);
        Assert.Equal(HttpStatusCode.OK, notVerified.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await notVerified.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").ValueKind);
        Assert.Empty(await ReleasesAsync(mine.BookingId));

        await VerifyAsync(mine);
        var released = await client.PostAsync(PathOf(mine.Token), null);
        var stillLocked = await client.PostAsync(PathOf(other.Token), null);

        Assert.Equal("no-store", released.Headers.CacheControl?.ToString());
        Assert.Equal("1111#", (await released.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, (await stillLocked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").ValueKind);
        var log = Assert.Single(await ReleasesAsync(mine.BookingId));
        Assert.Equal((mine.OrgId, AccessCodeReleaseChannels.CheckInScreen), (log.OrgId, log.Channel));
        Assert.Empty(await ReleasesAsync(other.BookingId));
    }

    private static string PathOf(string token) => $"/api/public/checkin/{token}/access-code";

    private async Task<Stay> SeedStayAsync(string lockCode)
    {
        var seed = await factory.SeedConfirmedBookingWithTokenAsync(numberOfGuests: 1);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var booking = await db.Bookings.IgnoreQueryFilters().SingleAsync(b => b.Id == seed.BookingId);
        var org = await db.Orgs.IgnoreQueryFilters().SingleAsync(o => o.Id == booking.OrgId);
        org.PlanTier = PlanTier.Agency;
        db.PropertyAccessCodes.Add(new PropertyAccessCode { OrgId = booking.OrgId, PropertyId = booking.PropertyId, EncryptedCode = lockCode });
        await db.SaveChangesAsync();
        var token = await new GuestCheckInService(db, NullLogger<GuestCheckInService>.Instance).CreateSessionAsync(seed.BookingId, booking.OrgId);
        var sessionId = await db.GuestCheckInSessions.IgnoreQueryFilters().Where(s => s.BookingId == seed.BookingId).Select(s => s.Id).SingleAsync();
        return new Stay(token, sessionId, seed.BookingId, seed.GuestId, booking.OrgId);
    }

    private async Task CompleteAsync(Guid sessionId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var session = await db.GuestCheckInSessions.IgnoreQueryFilters().SingleAsync(s => s.Id == sessionId);
        session.Status = GuestCheckInSessionStatus.Completo;
        session.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    private async Task VerifyAsync(Stay stay)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.BiometricVerificationLogs.Add(new BiometricVerificationLog
        {
            OrgId = stay.OrgId,
            BookingId = stay.BookingId,
            GuestId = stay.GuestId,
            Method = VerificationMethod.Operator,
            Outcome = BiometricOutcome.Accept,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private async Task<List<AccessCodeReleaseLog>> ReleasesAsync(Guid bookingId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Set<AccessCodeReleaseLog>().IgnoreQueryFilters().AsNoTracking().Where(l => l.BookingId == bookingId).ToListAsync();
    }

    private sealed record Stay(string Token, Guid SessionId, Guid BookingId, Guid GuestId, Guid OrgId);
}
