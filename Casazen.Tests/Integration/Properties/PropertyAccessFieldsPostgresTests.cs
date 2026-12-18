using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.CheckIn.Entities;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Core.Properties.Entities;
using Casazen.Core.Properties.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class PropertyAccessFieldsPostgresTests(WorkspaceFeaturesFactory factory) : IClassFixture<WorkspaceFeaturesFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Fields_AreWrittenAndListed_TheSecretNeverComesBack_AndAnotherOrgSeesNothing()
    {
        var hostId = $"auth0|fields-{Guid.NewGuid():N}";
        var otherId = $"auth0|fields-other-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        await factory.SeedPropertyAsync(otherId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        using var other = factory.CreateAuthenticatedClient(otherId, Manager);
        var url = $"/api/properties/{property.Id}/access-fields";

        var secret = await host.PostAsJsonAsync(url, new { key = "codice_portone", label = "Codice del portone", type = "Secret", visibility = "VerifiedGuest", value = "TEST4821" });
        var wifi = await host.PostAsJsonAsync(url, new
        {
            key = "rete_wifi",
            label = "Rete Wi-Fi",
            type = "Text",
            visibility = "Public",
            value = "Casa TEST",
            translations = new[] { new { language = "en", value = "Home TEST" } },
        });
        var looksLikeCode = await host.PostAsJsonAsync(url, new { key = "cassetta", label = "Cassetta", type = "Number", visibility = "Public", value = "4821" });

        Assert.Equal(HttpStatusCode.Created, secret.StatusCode);
        Assert.Equal(HttpStatusCode.Created, wifi.StatusCode);
        var warned = await looksLikeCode.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(warned.GetProperty("warnings").EnumerateArray(), w => w.GetString() == PropertyAccessFieldRules.PublicLooksLikeCode);

        var body = await host.GetStringAsync(url);
        Assert.DoesNotContain("TEST4821", body);
        var list = JsonDocument.Parse(body).RootElement;
        var door = Assert.Single(list.EnumerateArray(), f => f.GetProperty("key").GetString() == "codice_portone");
        Assert.Equal(JsonValueKind.Null, door.GetProperty("value").ValueKind);
        Assert.True(door.GetProperty("secretSet").GetBoolean());
        Assert.Equal("{{codice_portone}}", door.GetProperty("placeholder").GetString());

        var fieldId = (await wifi.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var changed = await host.PutAsJsonAsync($"{url}/{fieldId}", new { key = "rete_wifi", label = "Rete Wi-Fi", type = "Text", visibility = "Public", value = "Casa TEST 2" });
        var translation = Assert.Single((await changed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("translations").EnumerateArray());
        Assert.Equal("ToReview", translation.GetProperty("status").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"{url}/{fieldId}")).StatusCode);

        await factory.WithDbAsync(async db =>
        {
            var stored = await db.Database
                .SqlQuery<string>($"SELECT \"EncryptedSecret\" AS \"Value\" FROM \"PropertyAccessFields\" WHERE \"PropertyId\" = {property.Id} AND \"Key\" = 'codice_portone'")
                .SingleAsync();
            Assert.DoesNotContain("TEST4821", stored);
        });
    }

    [PostgresFact]
    public async Task Writes_AreRefused_ForATakenKey_APublicSecret_AndAnInvalidKey()
    {
        var hostId = $"auth0|fields-errors-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        var url = $"/api/properties/{property.Id}/access-fields";

        await host.PostAsJsonAsync(url, new { key = "wifi", label = "Wi-Fi", type = "Text", visibility = "Public", value = "Casa TEST" });
        var taken = await host.PostAsJsonAsync(url, new { key = "wifi", label = "Wi-Fi", type = "Text", visibility = "Public", value = "Altra TEST" });
        var publicSecret = await host.PostAsJsonAsync(url, new { key = "porta", label = "Porta", type = "Secret", visibility = "Public", value = "TEST1" });
        var badKey = await host.PostAsJsonAsync(url, new { key = "Codice Porta", label = "Porta", type = "Text", visibility = "Public", value = "x" });
        var builtIn = await host.PostAsJsonAsync(url, new { key = "guest_name", label = "Nome", type = "Text", visibility = "Public", value = "x" });

        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Contains(PropertyAccessFieldErrors.KeyTaken, await taken.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, publicSecret.StatusCode);
        Assert.Contains(PropertyAccessFieldErrors.SecretNotPrivate, await publicSecret.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badKey.StatusCode);
        Assert.Equal("key", (await badKey.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("field").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, builtIn.StatusCode);
    }

    [PostgresFact]
    public async Task TheOldAccessCode_IsListedAsAField_AndWritingItUpdatesTheSameCode()
    {
        var hostId = $"auth0|fields-legacy-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IAccessCodeService>().SetAccessCodeAsync(property.Id, "TEST1111", hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        var url = $"/api/properties/{property.Id}/access-fields";

        var legacy = Assert.Single((await host.GetFromJsonAsync<JsonElement>(url)).EnumerateArray());
        Assert.Equal(PropertyAccessFieldRules.LegacyAccessCodeKey, legacy.GetProperty("key").GetString());
        Assert.Equal("VerifiedGuest", legacy.GetProperty("visibility").GetString());
        Assert.True(legacy.GetProperty("secretSet").GetBoolean());

        var update = await host.PutAsJsonAsync($"{url}/{legacy.GetProperty("id").GetGuid()}",
            new { key = PropertyAccessFieldRules.LegacyAccessCodeKey, label = "Codice", type = "Secret", visibility = "VerifiedGuest", value = "TEST2222" });

        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        await factory.WithDbAsync(async db =>
        {
            Assert.Equal(1, await db.PropertyAccessCodes.IgnoreQueryFilters().CountAsync(c => c.PropertyId == property.Id));
            Assert.Equal("TEST2222", (await db.PropertyAccessCodes.IgnoreQueryFilters().SingleAsync(c => c.PropertyId == property.Id)).EncryptedCode);
            Assert.Equal(0, await db.Set<PropertyAccessField>().IgnoreQueryFilters().CountAsync(f => f.PropertyId == property.Id));
        });
    }

    [PostgresFact]
    public async Task GuestArea_ShowsPublicFields_AndRevealsASecretOnlyOnceTheIdentityIsApproved_DuringTheStay()
    {
        var hostId = $"auth0|fields-guest-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var booking = await factory.SeedBookingAsync(property, TimeProvider.System.TodayInRome().AddDays(-1));
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        var url = $"/api/properties/{property.Id}/access-fields";
        await host.PostAsJsonAsync(url, new { key = "codice_portone", label = "Codice del portone", type = "Secret", visibility = "VerifiedGuest", value = "TEST4821" });
        await host.PostAsJsonAsync(url, new { key = "rete_wifi", label = "Rete Wi-Fi", type = "Text", visibility = "Public", value = "Casa TEST" });
        await host.PostAsJsonAsync(url, new { key = "contatore", label = "Contatore", type = "Number", visibility = "Internal", value = "123456" });
        string token;
        using (var scope = factory.Services.CreateScope())
            token = (await scope.ServiceProvider.GetRequiredService<IGuestPortalLinkService>().GetOrCreateAsync(property.OrgId, booking.Id, null))!.Link.Token;
        using var guest = factory.CreateClient();
        var portal = $"/api/public/guest-portal/{token}/access-fields";

        var before = await guest.GetFromJsonAsync<JsonElement>(portal);
        var refused = await guest.PostAsync($"{portal}/codice_portone/reveal", null);

        Assert.Equal("rete_wifi", Assert.Single(before.EnumerateArray()).GetProperty("key").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains(PropertyAccessFieldErrors.NotReleased, await refused.Content.ReadAsStringAsync());

        await factory.WithDbAsync(async db =>
        {
            db.BiometricVerificationLogs.Add(new BiometricVerificationLog
            {
                OrgId = property.OrgId,
                BookingId = booking.Id,
                GuestId = booking.GuestId,
                Outcome = BiometricOutcome.Accept,
                Attempts = 1,
                ModelName = "TEST",
                ModelVersion = "TEST",
                IdempotencyKey = Guid.NewGuid().ToString("N"),
            });
            await db.SaveChangesAsync();
        });

        var after = await guest.GetFromJsonAsync<JsonElement>(portal);
        var door = Assert.Single(after.EnumerateArray(), f => f.GetProperty("key").GetString() == "codice_portone");
        Assert.True(door.GetProperty("secret").GetBoolean());
        Assert.Equal(JsonValueKind.Null, door.GetProperty("value").ValueKind);
        Assert.DoesNotContain(after.EnumerateArray(), f => f.GetProperty("key").GetString() == "contatore");

        var revealed = await guest.PostAsync($"{portal}/codice_portone/reveal", null);
        Assert.Equal(HttpStatusCode.OK, revealed.StatusCode);
        Assert.Equal("TEST4821", (await revealed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("value").GetString());
        await factory.WithDbAsync(async db =>
        {
            var log = await db.AccessCodeReleaseLogs.IgnoreQueryFilters().SingleAsync(l => l.BookingId == booking.Id);
            Assert.Equal(AccessCodeReleaseChannels.GuestArea, log.Channel);
        });
    }
}
