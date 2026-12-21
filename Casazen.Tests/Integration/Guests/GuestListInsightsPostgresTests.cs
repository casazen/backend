using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class GuestListInsightsFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:GuestListInsights"] = "true",
        }));
    }
}

public class GuestListInsightsPostgresTests(GuestListInsightsFactory factory) : IClassFixture<GuestListInsightsFactory>
{
    private const string Search = "/api/guests/search";

    [PostgresFact]
    public async Task Search_FlagOn_CountsFiltersAndDescribesTheGuestsOfTheCallerOrgOnly()
    {
        var w = await SeedWorldAsync();
        using var owner = factory.CreateAuthenticatedClient(w.OwnerId, "PropertyOwner");

        using var all = await PostAsync(owner, new { });
        var counts = all.RootElement.GetProperty("counts");
        Assert.Equal(
            """{"all":4,"inHouse":1,"arrivingSoon":2,"returning":2,"marketingConsent":2}""",
            counts.GetRawText());
        Assert.Equal(4, all.RootElement.GetProperty("totalCount").GetInt32());
        Assert.False(all.RootElement.GetProperty("personalDataHidden").GetBoolean());
        Assert.DoesNotContain(w.OtherOrgGuest, Ids(all));

        Assert.Equal([w.InHouse], Ids(await PostAsync(owner, new { status = "InHouse" })));
        // The two records of the same CRM profile are one person: both show the arrival in three days.
        Assert.Equal(new[] { w.Arriving, w.Past }.Order(), Ids(await PostAsync(owner, new { status = "ArrivingSoon" })).Order());
        Assert.Equal(new[] { w.Arriving, w.Past }.Order(), Ids(await PostAsync(owner, new { status = "Returning" })).Order());
        Assert.Equal(new[] { w.Arriving, w.Past }.Order(), Ids(await PostAsync(owner, new { status = "MarketingConsent" })).Order());
        Assert.Equal(new[] { w.Arriving, w.Past }.Order(), Ids(await PostAsync(owner, new { language = "DE" })).Order());
        Assert.Equal([w.Later], Ids(await PostAsync(owner, new { country = " de " })));
        Assert.Equal([w.Later], Ids(await PostAsync(owner, new { propertyId = w.SecondPropertyId })));
        var byArrival = Ids(await PostAsync(owner, new { sort = "NextArrival" }));
        Assert.Equal(w.InHouse, byArrival[0]);
        Assert.Equal(new[] { w.Arriving, w.Past }.Order(), byArrival.Skip(1).Take(2).Order());
        Assert.Equal(w.Later, byArrival[3]);

        using var returning = await PostAsync(owner, new { status = "Returning", sort = "NextArrival" });
        var arriving = returning.RootElement.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == w.Arriving);
        Assert.Equal(w.Arriving, arriving.GetProperty("id").GetGuid());
        Assert.Equal(2, arriving.GetProperty("staysCount").GetInt32());
        Assert.False(arriving.GetProperty("isInHouse").GetBoolean());
        Assert.Equal(w.ArrivingBooking, arriving.GetProperty("nextStay").GetProperty("bookingId").GetGuid());
        Assert.Equal(w.PastBooking, arriving.GetProperty("lastStay").GetProperty("bookingId").GetGuid());
        Assert.Equal(400m, arriving.GetProperty("totalSpent").GetDecimal());
        Assert.Equal("EUR", arriving.GetProperty("totalSpentCurrency").GetString());
        Assert.Equal("de", arriving.GetProperty("language").GetString());
        Assert.Equal("Granted", arriving.GetProperty("marketingConsent").GetString());
        Assert.Equal(["email"], arriving.GetProperty("marketingConsentChannels").EnumerateArray().Select(c => c.GetString()));
        Assert.NotNull(arriving.GetProperty("email").GetString());

        using var inHouse = await PostAsync(owner, new { status = "InHouse" });
        var guest = inHouse.RootElement.GetProperty("items")[0];
        Assert.True(guest.GetProperty("isInHouse").GetBoolean());
        Assert.Equal("Refused", guest.GetProperty("marketingConsent").GetString());
        using var later = await PostAsync(owner, new { propertyId = w.SecondPropertyId });
        Assert.Equal("ToAsk", later.RootElement.GetProperty("items")[0].GetProperty("marketingConsent").GetString());
    }

    [PostgresFact]
    public async Task Search_FlagOn_OtherOrgCountsNothingOfThisOrg()
    {
        var w = await SeedWorldAsync();
        using var other = factory.CreateAuthenticatedClient(w.OtherOwnerId, "PropertyOwner");

        using var page = await PostAsync(other, new { });

        Assert.Equal([w.OtherOrgGuest], Ids(page));
        Assert.Equal(1, page.RootElement.GetProperty("counts").GetProperty("all").GetInt32());
        Assert.Equal(1, page.RootElement.GetProperty("counts").GetProperty("inHouse").GetInt32());
        Assert.Empty(Ids(await PostAsync(other, new { propertyId = w.SecondPropertyId })));
    }

    [PostgresFact]
    public async Task Search_FlagOn_AccountantWithoutGuestRead_SeesStaysButNoContactNorConsent()
    {
        var w = await SeedWorldAsync();
        var accountantId = await OrgTeamHttp.AddMemberAsync(factory, w.OrgId, OrgRole.Accountant, ["short-rent"]);
        using var accountant = factory.CreateAuthenticatedClient(accountantId);

        using var page = await PostAsync(accountant, new { status = "Returning" });

        Assert.True(page.RootElement.GetProperty("personalDataHidden").GetBoolean());
        foreach (var item in page.RootElement.GetProperty("items").EnumerateArray())
        {
            Assert.Equal(JsonValueKind.Null, item.GetProperty("email").ValueKind);
            Assert.Equal(JsonValueKind.Null, item.GetProperty("phoneNumber").ValueKind);
            Assert.Equal(JsonValueKind.Null, item.GetProperty("marketingConsent").ValueKind);
            Assert.Equal(JsonValueKind.Null, item.GetProperty("marketingConsentChannels").ValueKind);
            Assert.Equal(2, item.GetProperty("staysCount").GetInt32());
        }

        Assert.Empty(Ids(await PostAsync(accountant, new { search = w.InHouseEmail })));
        Assert.Contains(w.InHouse, Ids(await PostAsync(accountant, new { search = "Inhouse" })));
        Assert.Equal(HttpStatusCode.Forbidden, (await accountant.GetAsync($"/api/guests/{w.InHouse}")).StatusCode);
        Assert.Equal(JsonValueKind.Null, page.RootElement.GetProperty("counts").GetProperty("marketingConsent").ValueKind);
        using var consentOnly = await accountant.PostAsJsonAsync("/api/guests/search", new { status = "MarketingConsent" });
        Assert.Equal(HttpStatusCode.Forbidden, consentOnly.StatusCode);
    }

    [PostgresFact]
    public async Task Search_ByGroup_KeepsTheGuestsOfItsProfiles_AndAnotherOrgsGroupIs404()
    {
        var w = await SeedWorldAsync();
        var segmentId = await SeedGroupAsync(w.OrgId, "de");
        using var owner = factory.CreateAuthenticatedClient(w.OwnerId, "PropertyOwner");
        using var other = factory.CreateAuthenticatedClient(w.OtherOwnerId, "PropertyOwner");

        using var page = await PostAsync(owner, new { segmentId });
        using var foreign = await other.PostAsJsonAsync(Search, new { segmentId });
        using var unknown = await owner.PostAsJsonAsync(Search, new { segmentId = Guid.NewGuid() });

        Assert.Equal(new[] { w.Arriving, w.Past }.Order(), Ids(page).Order());
        Assert.Equal(2, page.RootElement.GetProperty("counts").GetProperty("all").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("segment_not_found", (await unknown.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task Search_ByGroup_WithoutGuestRead_IsForbidden()
    {
        var w = await SeedWorldAsync();
        var segmentId = await SeedGroupAsync(w.OrgId, "de");
        var accountantId = await OrgTeamHttp.AddMemberAsync(factory, w.OrgId, OrgRole.Accountant, ["short-rent"]);
        using var accountant = factory.CreateAuthenticatedClient(accountantId);

        using var response = await accountant.PostAsJsonAsync(Search, new { segmentId });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private async Task<Guid> SeedGroupAsync(Guid orgId, string language)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var segment = new GuestSegment
        {
            OrgId = orgId,
            Name = "Ospiti di lingua tedesca TEST",
            ConditionJson = JsonSerializer.Serialize(new Condition
            {
                Groups = [new ConditionGroup { Rules = [new ConditionRule { FieldId = "language", Operator = "in", Value = new[] { language } }] }],
            }),
        };
        db.GuestSegments.Add(segment);
        await db.SaveChangesAsync();
        return segment.Id;
    }

    private async Task<World> SeedWorldAsync()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var otherOwnerId = $"auth0|guest-list-other-{Guid.NewGuid():N}";
        var otherProperty = await factory.SeedPropertyAsync(otherOwnerId);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var casa = HostScopeScenario.NewProperty(orgId, ownerId, "Casa TEST Uno");
        var casa2 = HostScopeScenario.NewProperty(orgId, ownerId, "Casa TEST Due");
        db.Properties.AddRange(casa, casa2);

        var profile = new GuestCrmProfile
        {
            OrgId = orgId,
            CompositeKeyHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            ConfirmedMarketingEmail = "anna.test@example.com",
            MarketingConsentEmail = true,
            Language = "de",
        };
        db.GuestCrmProfiles.Add(profile);

        var inHouseEmail = $"inhouse.{Guid.NewGuid():N}@example.com";
        var inHouse = NewGuest(orgId, "Inhouse", inHouseEmail, "IT");
        inHouse.ConsentDate = DateTime.UtcNow.AddDays(-2);
        var arriving = NewGuest(orgId, "Anna", "anna.test@example.com", string.Empty);
        arriving.GuestCrmProfileId = profile.Id;
        var past = NewGuest(orgId, "Anna", "anna.old@example.com", string.Empty);
        past.GuestCrmProfileId = profile.Id;
        var later = NewGuest(orgId, "Lukas", $"lukas.{Guid.NewGuid():N}@example.com", "DE");
        var foreign = NewGuest(otherProperty.OrgId, "Altro", $"altro.{Guid.NewGuid():N}@example.com", "IT");
        db.Guests.AddRange(inHouse, arriving, past, later, foreign);

        var today = TimeProvider.System.TodayInRome();
        db.Bookings.AddRange(
            NewBooking(casa, inHouse.Id, today.AddDays(-1), today.AddDays(2)),
            NewBooking(otherProperty, foreign.Id, today.AddDays(-1), today.AddDays(2)),
            NewBooking(casa2, later.Id, today.AddDays(20), today.AddDays(22)),
            NewBooking(casa, later.Id, today.AddDays(30), today.AddDays(32), BookingStatus.Cancelled));
        var arrivingBooking = NewBooking(casa, arriving.Id, today.AddDays(3), today.AddDays(5));
        var pastBooking = NewBooking(casa, past.Id, today.AddDays(-30), today.AddDays(-28));
        db.Bookings.AddRange(arrivingBooking, pastBooking);
        await db.SaveChangesAsync();

        return new World(
            ownerId, otherOwnerId, orgId, casa2.Id, inHouse.Id, inHouseEmail, arriving.Id, past.Id, later.Id, foreign.Id,
            arrivingBooking.Id, pastBooking.Id);
    }

    private static Guest NewGuest(Guid orgId, string lastName, string email, string country) => new()
    {
        OrgId = orgId,
        FirstName = "Ospite",
        LastName = lastName,
        Email = email,
        PhoneNumber = "+390000000000",
        Country = country,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    private static Booking NewBooking(Property property, Guid guestId, DateTime checkIn, DateTime checkOut, BookingStatus status = BookingStatus.Confirmed) => new()
    {
        PropertyId = property.Id,
        OrgId = property.OrgId,
        GuestId = guestId,
        CheckInDate = checkIn,
        CheckOutDate = checkOut,
        NumberOfGuests = 2,
        Status = status,
        Source = BookingSource.Direct,
        BasePrice = 200m,
        TotalPrice = 200m,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    private static async Task<JsonDocument> PostAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync(Search, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text);
    }

    private static List<Guid> Ids(JsonDocument page) =>
        page.RootElement.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetGuid()).ToList();

    private sealed record World(
        string OwnerId,
        string OtherOwnerId,
        Guid OrgId,
        Guid SecondPropertyId,
        Guid InHouse,
        string InHouseEmail,
        Guid Arriving,
        Guid Past,
        Guid Later,
        Guid OtherOrgGuest,
        Guid ArrivingBooking,
        Guid PastBooking);
}

public class GuestListInsightsFlagOffPostgresTests(CasazenWebApplicationFactory factory) : IClassFixture<CasazenWebApplicationFactory>
{
    [PostgresFact]
    public async Task Search_FlagOff_AccountantIsForbidden_AndTheOwnerGetsNoCounts()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var accountantId = await OrgTeamHttp.AddMemberAsync(factory, orgId, OrgRole.Accountant, ["short-rent"]);
        using var accountant = factory.CreateAuthenticatedClient(accountantId);
        using var owner = factory.CreateAuthenticatedClient(ownerId, "PropertyOwner");

        var forbidden = await accountant.PostAsJsonAsync("/api/guests/search", new { });
        var listed = await owner.PostAsJsonAsync("/api/guests/search", new { status = "InHouse" });

        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        using var page = JsonDocument.Parse(await listed.Content.ReadAsStringAsync());
        Assert.False(page.RootElement.TryGetProperty("counts", out _));
    }
}
