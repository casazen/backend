using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Properties;

public sealed class PropertyGeneralDetailsFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:PropertyGeneralDetails"] = "true" }));
    }
}

public class PropertyGeneralDetailsPostgresTests(PropertyGeneralDetailsFactory factory, WorkspaceFeaturesFactory flagOff)
    : IClassFixture<PropertyGeneralDetailsFactory>, IClassFixture<WorkspaceFeaturesFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    [PostgresFact]
    public async Task Update_GeneralDetails_AreSavedReadBack_AndNotOverwrittenByAnUnrelatedSave()
    {
        var hostId = $"auth0|general-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var saved = await host.PutAsJsonAsync($"/api/properties/{property.Id}", new
        {
            checkInTo = "20:00",
            regionalCode = " 058091-cni-00042 ",
            standardOccupancy = 3,
            minimumOccupancy = 2,
            lateArrivalUntil = "22:00",
        });
        var renamed = await host.PutAsJsonAsync($"/api/properties/{property.Id}", new { name = "Casa TEST rinominata" });

        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        Assert.True(renamed.IsSuccessStatusCode, await renamed.Content.ReadAsStringAsync());
        var read = await host.GetFromJsonAsync<JsonElement>($"/api/properties/{property.Id}");
        Assert.Equal("058091-CNI-00042", read.GetProperty("regionalCode").GetString());
        Assert.Equal(3, read.GetProperty("standardOccupancy").GetInt32());
        Assert.Equal(2, read.GetProperty("minimumOccupancy").GetInt32());
        Assert.StartsWith("22:00", read.GetProperty("lateArrivalUntil").GetString());
    }

    [PostgresFact]
    public async Task Update_GeneralDetailsOutsideTheRules_AreLocalized422s()
    {
        var hostId = $"auth0|general-422-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        host.DefaultRequestHeaders.AcceptLanguage.ParseAdd("it");

        await AssertProblemAsync(host, property.Id, new { standardOccupancy = 5 }, "property_standard_occupancy_invalid");
        await AssertProblemAsync(host, property.Id, new { standardOccupancy = 2, minimumOccupancy = 3 }, "property_minimum_occupancy_invalid");
        await AssertProblemAsync(host, property.Id, new { checkInTo = "20:00", lateArrivalUntil = "19:00" }, "property_late_arrival_invalid");
        await AssertProblemAsync(host, property.Id, new { regionalCode = "<b>" }, "property_regional_code_invalid");

        Assert.Equal(HttpStatusCode.NoContent, (await host.PutAsJsonAsync($"/api/properties/{property.Id}", new { standardOccupancy = 4 })).StatusCode);
        await AssertProblemAsync(host, property.Id, new { maxGuests = 3 }, "property_standard_occupancy_invalid");
    }

    [PostgresFact]
    public async Task LateArrivalSupplement_OnlyAnExtraOfferedOnTheProperty_IsLinked_AndReadWithItsPrice()
    {
        var hostId = $"auth0|general-extra-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var offered = await SeedExtraAsync(property.OrgId, [property.Id]);
        var elsewhere = await SeedExtraAsync(property.OrgId, [Guid.NewGuid()]);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        await AssertProblemAsync(host, property.Id, new { lateArrivalSupplementId = elsewhere }, "property_late_arrival_supplement_invalid");
        var linked = await host.PutAsJsonAsync($"/api/properties/{property.Id}", new { checkInTo = "20:00", lateArrivalSupplementId = offered });
        Assert.True(linked.IsSuccessStatusCode, await linked.Content.ReadAsStringAsync());

        var supplement = (await host.GetFromJsonAsync<JsonElement>($"/api/properties/{property.Id}")).GetProperty("lateArrivalSupplement");
        Assert.Equal(offered, supplement.GetProperty("id").GetGuid());
        Assert.Equal(20m, supplement.GetProperty("price").GetDecimal());
        Assert.Equal("EUR", supplement.GetProperty("currency").GetString());
        Assert.StartsWith("20:00", supplement.GetProperty("appliesAfter").GetString());
    }

    [PostgresFact]
    public async Task Duplicate_CopiesTheSheet_WithoutTheCin_AndAskForAnotherUnitAtTheSameAddress()
    {
        var hostId = $"auth0|general-dup-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var sameUnit = await host.PostAsJsonAsync($"/api/properties/{property.Id}/duplicate", new { });
        Assert.Equal(HttpStatusCode.Conflict, sameUnit.StatusCode);

        var response = await host.PostAsJsonAsync($"/api/properties/{property.Id}/duplicate", new { unit = "2" });
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        var copy = JsonSerializer.Deserialize<JsonElement>(text);
        var copyId = copy.GetProperty("id").GetGuid();
        Assert.NotEqual(property.Id, copyId);
        Assert.Equal($"{property.Name} (copia)", copy.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, copy.GetProperty("cinCode").ValueKind);
        Assert.Equal(property.Address, copy.GetProperty("address").GetString());
        Assert.Equal(property.MaxGuests, copy.GetProperty("maxGuests").GetInt32());

        var stored = await LoadAsync(copyId);
        Assert.Equal(PropertyComplianceStatus.Pending, stored.ComplianceStatus);
        Assert.Empty(stored.PhotoUrls);
    }

    [PostgresFact]
    public async Task Archive_RefusedWithAStayToCome_ThenHidesThePropertyFromTheList_UntilUnarchived()
    {
        var hostId = $"auth0|general-arch-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var bookingId = await SeedConfirmedStayAsync(property);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        var refused = await host.PostAsync($"/api/properties/{property.Id}/archive", null);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("property_archive_has_upcoming_bookings", await refused.Content.ReadAsStringAsync());

        await CancelAsync(bookingId);
        var archived = await host.PostAsync($"/api/properties/{property.Id}/archive", null);
        Assert.True(archived.IsSuccessStatusCode, await archived.Content.ReadAsStringAsync());
        Assert.True((await archived.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("isArchived").GetBoolean());

        var list = await host.GetFromJsonAsync<JsonElement>("/api/properties");
        Assert.DoesNotContain(list.EnumerateArray(), p => p.GetProperty("id").GetGuid() == property.Id);
        var archivedList = await host.GetFromJsonAsync<JsonElement>("/api/properties?archived=true");
        Assert.Contains(archivedList.EnumerateArray(), p => p.GetProperty("id").GetGuid() == property.Id);
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync($"/api/properties/{property.Id}")).StatusCode);

        var renamed = await host.PutAsJsonAsync($"/api/properties/{property.Id}", new { name = "Casa TEST archiviata" });
        Assert.True(renamed.IsSuccessStatusCode, await renamed.Content.ReadAsStringAsync());
        Assert.NotNull((await LoadAsync(property.Id)).ArchivedAt);

        var restored = await host.PostAsync($"/api/properties/{property.Id}/unarchive", null);
        Assert.True(restored.IsSuccessStatusCode, await restored.Content.ReadAsStringAsync());
        list = await host.GetFromJsonAsync<JsonElement>("/api/properties");
        Assert.Contains(list.EnumerateArray(), p => p.GetProperty("id").GetGuid() == property.Id);
    }

    [PostgresFact]
    public async Task SheetActions_OfAnotherOrg_AreNotFound()
    {
        var property = await factory.SeedPropertyAsync($"auth0|general-owner-{Guid.NewGuid():N}");
        var strangerId = $"auth0|general-stranger-{Guid.NewGuid():N}";
        await factory.SeedOrgForOwnerAsync(strangerId);
        using var stranger = factory.CreateAuthenticatedClient(strangerId, Manager);

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/properties/{property.Id}/archive", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync($"/api/properties/{property.Id}/duplicate", new { unit = "9" })).StatusCode);
        Assert.Null((await LoadAsync(property.Id)).ArchivedAt);
    }

    [PostgresFact]
    public async Task FlagOff_TheFieldsAreIgnored_AndTheActionsAnswer404()
    {
        var hostId = $"auth0|general-off-{Guid.NewGuid():N}";
        var property = await flagOff.SeedPropertyAsync(hostId);
        using var host = flagOff.CreateAuthenticatedClient(hostId, Manager);

        var saved = await host.PutAsJsonAsync($"/api/properties/{property.Id}", new { regionalCode = "CIR-1", standardOccupancy = 99 });
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var read = await host.GetFromJsonAsync<JsonElement>($"/api/properties/{property.Id}");
        Assert.False(read.TryGetProperty("regionalCode", out _));
        Assert.Equal(HttpStatusCode.NotFound, (await host.PostAsync($"/api/properties/{property.Id}/archive", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.PostAsJsonAsync($"/api/properties/{property.Id}/duplicate", new { })).StatusCode);
    }

    [PostgresFact]
    public async Task AgencyLateArrival_IsSavedInTheOrgSettings_WithItsAuthor_AndInheritedByAPropertyWithoutItsOwn()
    {
        var hostId = $"auth0|general-agency-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var own = await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);
        var settings = await host.GetFromJsonAsync<JsonElement>("/api/orgs/me/settings");
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("propertyDefaults").GetProperty("lateArrivalUntil").ValueKind);
        var ownSaved = await host.PutAsJsonAsync($"/api/properties/{own.Id}", new { checkInTo = "20:00", lateArrivalUntil = "21:30" });
        Assert.True(ownSaved.IsSuccessStatusCode, await ownSaved.Content.ReadAsStringAsync());

        var saved = await host.PutAsJsonAsync("/api/orgs/me/settings", new
        {
            name = settings.GetProperty("name").GetString(),
            slug = settings.GetProperty("slug").GetString(),
            contactEmail = "agenzia-test@example.com",
            defaultLateArrivalUntil = "23:00",
        });

        var text = await saved.Content.ReadAsStringAsync();
        Assert.True(saved.IsSuccessStatusCode, text);
        var body = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.StartsWith("23:00", body.GetProperty("propertyDefaults").GetProperty("lateArrivalUntil").GetString());
        Assert.Equal(JsonValueKind.String, body.GetProperty("updatedAt").ValueKind);
        Assert.Equal(hostId, body.GetProperty("updatedBy").GetProperty("userId").GetString());
        var inherited = (await host.GetFromJsonAsync<JsonElement>($"/api/properties/{property.Id}")).GetProperty("lateArrivalEffective");
        Assert.Equal("23:00", inherited.GetProperty("value").GetString());
        Assert.Equal("Agency", inherited.GetProperty("source").GetString());
        var kept = (await host.GetFromJsonAsync<JsonElement>($"/api/properties/{own.Id}")).GetProperty("lateArrivalEffective");
        Assert.Equal("21:30", kept.GetProperty("value").GetString());
        Assert.Equal("Property", kept.GetProperty("source").GetString());
    }

    [PostgresFact]
    public async Task Export_IsTheCsvOfTheCallersProperties_Only()
    {
        var hostId = $"auth0|general-export-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        var foreign = await factory.SeedPropertyAsync($"auth0|general-export-other-{Guid.NewGuid():N}");
        using var host = factory.CreateAuthenticatedClient(hostId, Manager);

        using var response = await host.GetAsync("/api/properties/export");
        using var one = await host.GetAsync($"/api/properties/export?propertyId={property.Id}");
        using var other = await host.GetAsync($"/api/properties/export?propertyId={foreign.Id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        var lines = (await response.Content.ReadAsStringAsync()).TrimStart('\uFEFF').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("id;name;short_code;", lines[0]);
        Assert.Single(lines.Skip(1));
        Assert.StartsWith(property.Id.ToString("D") + ";", lines[1]);
        Assert.DoesNotContain(foreign.Id.ToString("D"), string.Join('\n', lines));
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    [PostgresFact]
    public async Task FlagOff_NoExport_AndNoAgencyLateArrival()
    {
        var hostId = $"auth0|general-off-agency-{Guid.NewGuid():N}";
        await flagOff.SeedPropertyAsync(hostId);
        using var host = flagOff.CreateAuthenticatedClient(hostId, Manager);

        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/api/properties/export")).StatusCode);
        var settings = await host.GetFromJsonAsync<JsonElement>("/api/orgs/me/settings");
        Assert.False(settings.TryGetProperty("propertyDefaults", out _));
    }

    private static async Task AssertProblemAsync(HttpClient host, Guid propertyId, object body, string code)
    {
        var response = await host.PutAsJsonAsync($"/api/properties/{propertyId}", body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, text);
        var problem = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal(code, problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("detail").GetString()));
    }

    private async Task<Guid> SeedExtraAsync(Guid orgId, Guid[] propertyIds)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var extra = new GuestHostExtra { OrgId = orgId, PropertyIds = propertyIds, Name = "Arrivo tardi TEST", Price = 20m, Pricing = GuestHostExtraPricing.Fixed };
        db.GuestHostExtras.Add(extra);
        await db.SaveChangesAsync();
        return extra.Id;
    }

    private async Task<Guid> SeedConfirmedStayAsync(Property property)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var guest = new Guest { OrgId = property.OrgId, FirstName = "Anna", LastName = "Prova", Email = $"anna.{Guid.NewGuid():N}@example.com" };
        var today = TimeProvider.System.TodayInRome();
        var booking = new Booking
        {
            PropertyId = property.Id,
            OrgId = property.OrgId,
            GuestId = guest.Id,
            CheckInDate = today.AddDays(20),
            CheckOutDate = today.AddDays(23),
            NumberOfGuests = 2,
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Manual,
            BasePrice = 300m,
            TotalPrice = 300m,
        };
        db.AddRange(guest, booking);
        await db.SaveChangesAsync();
        return booking.Id;
    }

    private async Task CancelAsync(Guid bookingId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var booking = await db.Bookings.IgnoreQueryFilters().SingleAsync(b => b.Id == bookingId);
        booking.Status = BookingStatus.Cancelled;
        await db.SaveChangesAsync();
    }

    private async Task<Property> LoadAsync(Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Properties.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == id);
    }
}
