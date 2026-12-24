using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Operations.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Web.Operations.Mapping;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class StayJourneyPostgresTests(WorkspaceFeaturesFactory factory) : IClassFixture<WorkspaceFeaturesFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Journey_WithoutCheckInLink_IsTheHostsTurn_AndBlocksNearArrival()
    {
        var hostId = $"auth0|journey-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(1));
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var journey = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}/stay-journey");

        var steps = journey.GetProperty("steps").EnumerateArray().ToList();
        Assert.Equal("payment", steps[0].GetProperty("key").GetString());
        var checkIn = steps.Single(s => s.GetProperty("key").GetString() == "checkin");
        Assert.Equal("Blocked", checkIn.GetProperty("state").GetString());
        Assert.Equal("checkin", checkIn.GetProperty("task").GetString());
        Assert.True(journey.GetProperty("arrivalBlocked").GetBoolean());
        Assert.Equal("checkin", journey.GetProperty("blockedReason").GetString());

        var calendar = await host.GetFromJsonAsync<JsonElement>(
            $"/api/calendar?from={DateTime.UtcNow.AddDays(1):yyyy-MM-dd}&to={DateTime.UtcNow.AddDays(3):yyyy-MM-dd}&propertyIds={property.Id}");
        var item = calendar.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == booking.Id);
        Assert.True(item.GetProperty("arrivalBlocked").GetBoolean());
        Assert.Equal("checkin", item.GetProperty("arrivalBlockedReason").GetString());
        Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("arrivalBlockedText").GetString()));
    }

    [PostgresTheory]
    [InlineData("it", "Ospite · 1 di 3")]
    [InlineData("en", "Guest · 1 of 3")]
    public void ShortText_OfTheCheckInUnderWay_CountsTheGuests_AndIsNullForAStepWithoutOne(string language, string expected)
    {
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        try
        {
            using var scope = factory.Services.CreateScope();
            var texts = scope.ServiceProvider.GetRequiredService<StayJourneyTexts>();

            Assert.Equal(expected, texts.Short(new StayStepText("checkin_progress", [1, 3])));
            Assert.Null(texts.Short(new StayStepText("checkin_expired", [])));
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }

    [PostgresFact]
    public async Task Journey_CompletedCheckIn_StaysDone_WhenANewPhotoLinkIsOpenedLater()
    {
        var hostId = $"auth0|journey-redo-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(1));
        var now = DateTime.UtcNow;
        await factory.WithDbAsync(async db =>
        {
            db.GuestCheckInSessions.AddRange(
                CheckInSession(booking, GuestCheckInSessionStatus.Completo, now.AddDays(-1)),
                CheckInSession(booking, GuestCheckInSessionStatus.Inviato, now.AddHours(-1)));
            await db.SaveChangesAsync();
        });
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var journey = await host.GetFromJsonAsync<JsonElement>($"/api/bookings/{booking.Id}/stay-journey");

        var checkIn = journey.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("key").GetString() == "checkin");
        Assert.Equal("Done", checkIn.GetProperty("state").GetString());
        Assert.False(journey.GetProperty("arrivalBlocked").GetBoolean());
    }

    private static GuestCheckInSession CheckInSession(Booking booking, GuestCheckInSessionStatus status, DateTime createdAt) => new()
    {
        OrgId = booking.OrgId,
        BookingId = booking.Id,
        TokenHash = Guid.NewGuid().ToString("N"),
        Status = status,
        ExpiresAt = createdAt.AddDays(7),
        CompletedAt = status == GuestCheckInSessionStatus.Completo ? createdAt.AddMinutes(30) : null,
        CreatedAt = createdAt,
        UpdatedAt = createdAt,
    };

    [PostgresFact]
    public async Task Journey_OfAnotherOrg_IsNotFound()
    {
        var hostId = $"auth0|journey-own-{Guid.NewGuid():N}";
        var otherId = $"auth0|journey-other-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        await factory.SeedPropertyAsync(otherId);
        var booking = await factory.SeedBookingAsync(property, DateTime.UtcNow.AddDays(10));
        using var other = factory.CreateAuthenticatedClient(otherId, Manager);

        var response = await other.GetAsync($"/api/bookings/{booking.Id}/stay-journey");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [PostgresFact]
    public async Task Settings_RefuseRequiredStepsAndOddThresholds_AndSaveTheRest()
    {
        var hostId = $"auth0|journey-settings-{Guid.NewGuid():N}";
        await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, "PropertyOwner");

        var odd = await host.PutAsJsonAsync("/api/settings/stay-journey", new { blockedThresholdHours = 36, disabledSteps = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, odd.StatusCode);
        Assert.Contains("stay_journey_threshold_invalid", await odd.Content.ReadAsStringAsync());

        var required = await host.PutAsJsonAsync("/api/settings/stay-journey", new { blockedThresholdHours = 24, disabledSteps = new[] { "identity" } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, required.StatusCode);
        Assert.Contains("stay_journey_step_required", await required.Content.ReadAsStringAsync());

        var saved = await host.PutAsJsonAsync("/api/settings/stay-journey", new
        {
            blockedThresholdHours = 24,
            disabledSteps = new[] { "cleaning" },
            guestReminders = new { sevenDaysBefore = false, twoDaysBefore = true, arrivalDayAt10 = true },
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var read = await host.GetFromJsonAsync<JsonElement>("/api/settings/stay-journey");
        Assert.Equal(24, read.GetProperty("blockedThresholdHours").GetInt32());
        Assert.False(read.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("key").GetString() == "cleaning").GetProperty("enabled").GetBoolean());
        Assert.False(read.GetProperty("guestReminders").GetProperty("sevenDaysBefore").GetBoolean());
    }

    [PostgresFact]
    public async Task Settings_Save_RecordsTheAuthorAndTheDate_ReadBackByTheOrgOnly()
    {
        var hostId = $"auth0|journey-author-{Guid.NewGuid():N}";
        var otherId = $"auth0|journey-author-other-{Guid.NewGuid():N}";
        await factory.SeedPropertyAsync(hostId);
        await factory.SeedPropertyAsync(otherId);
        var before = DateTime.UtcNow.AddSeconds(-1);
        using var host = factory.CreateAuthenticatedClient(hostId, "PropertyOwner");
        using var other = factory.CreateAuthenticatedClient(otherId, "PropertyOwner");

        var saved = await host.PutAsJsonAsync("/api/settings/stay-journey", new
        {
            blockedThresholdHours = 24,
            disabledSteps = Array.Empty<string>(),
            guestReminders = new { sevenDaysBefore = true, twoDaysBefore = true, arrivalDayAt10 = true },
        });
        var read = await host.GetFromJsonAsync<JsonElement>("/api/settings/stay-journey");
        var otherRead = await other.GetFromJsonAsync<JsonElement>("/api/settings/stay-journey");

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var savedBody = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(hostId, savedBody.GetProperty("updatedBy").GetProperty("userId").GetString());
        Assert.Equal(hostId, read.GetProperty("updatedBy").GetProperty("userId").GetString());
        Assert.Equal("Test O.", read.GetProperty("updatedBy").GetProperty("displayName").GetString());
        Assert.True(read.GetProperty("updatedAt").GetDateTime().ToUniversalTime() >= before);
        Assert.DoesNotContain("@example.com", read.GetRawText());
        Assert.Equal(JsonValueKind.Null, otherRead.GetProperty("updatedBy").ValueKind);
        Assert.Equal(JsonValueKind.Null, otherRead.GetProperty("updatedAt").ValueKind);
    }
}
