using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class PropertyStartingValuesPostgresTests(OrgSettingsPanelsFactory factory) : IClassFixture<OrgSettingsPanelsFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    private const string Defaults = "/api/orgs/me/property-defaults";

    [PostgresFact]
    public async Task Defaults_SaveTheTwoHalvesAndStayInTheOrg()
    {
        var (host, _) = await HostAsync("round");
        var (other, _) = await HostAsync("round-other");

        var empty = await host.GetFromJsonAsync<JsonElement>(Defaults);
        Assert.Equal(14, empty.EnumerateObject().Count());
        Assert.All(empty.EnumerateObject(), field => Assert.Equal(JsonValueKind.Null, field.Value.ValueKind));

        await SaveSheetAsync(host);
        var pricing = await SavePricingAsync(host);

        Assert.Equal("15:00:00", pricing.GetProperty("checkInFrom").GetString());
        Assert.Equal("22:00:00", pricing.GetProperty("lateArrivalUntil").GetString());
        Assert.Equal(60m, pricing.GetProperty("cleaningFee").GetDecimal());
        Assert.Equal(5m, pricing.GetProperty("weeklyDiscountPercent").GetDecimal());
        Assert.NotEqual(JsonValueKind.Null, pricing.GetProperty("updatedAt").ValueKind);
        Assert.Equal("Test Owner", pricing.GetProperty("updatedBy").GetProperty("displayName").GetString());
        var settings = await host.GetFromJsonAsync<JsonElement>("/api/orgs/me/settings");
        Assert.Contains("22:00", settings.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, (await other.GetFromJsonAsync<JsonElement>(Defaults)).GetProperty("cleaningFee").ValueKind);
    }

    [PostgresFact]
    public async Task Defaults_ValuesTheHouseWouldRefuse_AreRefused()
    {
        var (host, _) = await HostAsync("invalid");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.PutAsJsonAsync($"{Defaults}/values", new { checkInFrom = "15:00", lateArrivalUntil = "14:00" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.PutAsJsonAsync($"{Defaults}/values", new { cancellationPolicyId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PutAsJsonAsync($"{Defaults}/values", new { cleaningFee = -1 })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.PutAsJsonAsync($"{Defaults}/pricing", new { minNights = 31 })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.PutAsJsonAsync($"{Defaults}/pricing", new { weekendSurchargePercent = 101 })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await host.PutAsJsonAsync($"{Defaults}/pricing", new { weeklyDiscountPercent = 0 })).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await host.GetFromJsonAsync<JsonElement>(Defaults)).GetProperty("updatedAt").ValueKind);
    }

    [PostgresFact]
    public async Task Create_TakesTheValuesTheRequestLeavesOut_AndKeepsTheOnesItSends()
    {
        var (host, existing) = await HostAsync("create");
        await SaveSheetAsync(host);
        await SavePricingAsync(host);

        var bare = await CreateAsync(host, new Dictionary<string, object?>());
        var own = await CreateAsync(host, new Dictionary<string, object?>
        {
            ["cleaningFee"] = 0,
            ["damageDeposit"] = 500,
            ["weekendSurchargePercent"] = 0,
            ["minNights"] = 4,
            ["checkInFrom"] = "17:00",
        });
        var monthly = await CreateAsync(host, new Dictionary<string, object?> { ["rentalMode"] = "Long" });

        Assert.Equal(new TimeOnly(15, 0), bare.CheckInFrom);
        Assert.Equal(new TimeOnly(10, 0), bare.CheckOutBy);
        Assert.Equal((200m, 60m, 10m), (bare.DamageDeposit, bare.CleaningFee, bare.WeekendSurchargePercent));
        Assert.Equal((2, 30m, 15m), (bare.MinNights, bare.PetFee, bare.ExtraGuestFeePerNight));
        Assert.Null(bare.LateArrivalUntil);
        Assert.Equal([(7, 5m), (28, 15m)], await DiscountsAsync(bare.Id));

        Assert.Equal((500m, 0m, 0m), (own.DamageDeposit, own.CleaningFee, own.WeekendSurchargePercent));
        Assert.Equal((4, new TimeOnly(17, 0)), (own.MinNights, own.CheckInFrom));
        Assert.Equal(30m, own.PetFee);

        Assert.Equal((0m, 0m), (monthly.CleaningFee, monthly.DamageDeposit));
        Assert.Empty(await DiscountsAsync(monthly.Id));

        var untouched = await LoadAsync(existing.Id);
        Assert.Equal((50m, 200m, (int?)null), (untouched.CleaningFee, untouched.DamageDeposit, untouched.MinNights));
        Assert.Empty(await DiscountsAsync(existing.Id));
    }

    [PostgresFact]
    public async Task Bulk_PreviewSaysWhatApplyThenChanges()
    {
        var (host, first) = await HostAsync("bulk");
        var second = await CreateAsync(host, new Dictionary<string, object?> { ["cleaningFee"] = 75.5 });
        var body = new { propertyIds = new[] { first.Id, second.Id }, field = "cleaningFee", value = "75.50" };

        var preview = await OrgSettingsPanelsFactory.JsonAsync(await host.PostAsJsonAsync("/api/properties/bulk-settings/preview", body));
        Assert.Equal(50m, (await LoadAsync(first.Id)).CleaningFee);
        var applied = await OrgSettingsPanelsFactory.JsonAsync(await host.PostAsJsonAsync("/api/properties/bulk-settings/apply", body));

        Assert.Equal(preview.GetRawText(), applied.GetRawText());
        Assert.Equal(("cleaningFee", 1), (applied.GetProperty("field").GetString(), applied.GetProperty("changedCount").GetInt32()));
        var items = applied.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(("50", "75.5", true), (items[0].GetProperty("current").GetString(), items[0].GetProperty("next").GetString(), items[0].GetProperty("changes").GetBoolean()));
        Assert.False(items[1].GetProperty("changes").GetBoolean());
        Assert.Equal(75.5m, (await LoadAsync(first.Id)).CleaningFee);
    }

    [PostgresTheory]
    [InlineData("checkInFrom", "16:30")]
    [InlineData("checkOutBy", "10:00")]
    [InlineData("lateArrivalUntil", "23:00")]
    [InlineData("damageDeposit", "300")]
    [InlineData("minNights", "3")]
    [InlineData("weekendSurchargePercent", "12.5")]
    [InlineData("weeklyDiscountPercent", "7")]
    [InlineData("monthlyDiscountPercent", "20")]
    [InlineData("petFee", "25")]
    [InlineData("extraGuestFeePerNight", "12")]
    [InlineData("cancellationPolicyId", null)]
    public async Task Bulk_EveryFieldIsWrittenAndReadBack(string field, string? value)
    {
        var (host, property) = await HostAsync($"field-{field}");
        if (field == "cancellationPolicyId")
        {
            var policies = await host.GetFromJsonAsync<JsonElement>("/api/properties/cancellation-policies");
            value = policies.EnumerateArray().First().GetProperty("id").GetString();
        }

        var applied = await host.PostAsJsonAsync("/api/properties/bulk-settings/apply", new { propertyIds = new[] { property.Id }, field, value });
        Assert.True(applied.IsSuccessStatusCode, await applied.Content.ReadAsStringAsync());
        var again = await OrgSettingsPanelsFactory.JsonAsync(
            await host.PostAsJsonAsync("/api/properties/bulk-settings/preview", new { propertyIds = new[] { property.Id }, field, value }));

        var item = again.GetProperty("items").EnumerateArray().Single();
        Assert.Equal(value, item.GetProperty("current").GetString());
        Assert.False(item.GetProperty("changes").GetBoolean());
    }

    [PostgresFact]
    public async Task Bulk_KeepsTheOtherDiscountsAndClearsTheOneAsked()
    {
        var (host, property) = await HostAsync("discounts");
        foreach (var (field, value) in new[] { ("weeklyDiscountPercent", "7"), ("monthlyDiscountPercent", "20"), ("weeklyDiscountPercent", (string?)null) })
        {
            var response = await host.PostAsJsonAsync("/api/properties/bulk-settings/apply", new { propertyIds = new[] { property.Id }, field, value });
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }

        Assert.Equal([(28, 20m)], await DiscountsAsync(property.Id));
    }

    [PostgresFact]
    public async Task Bulk_OnePropertyThatCannotChange_ChangesNone()
    {
        var (host, first) = await HostAsync("atomic");
        var second = await CreateAsync(host, new Dictionary<string, object?> { ["checkInTo"] = "18:00" });
        await SetCheckInToAsync(second.Id, new TimeOnly(18, 0));

        var response = await host.PostAsJsonAsync(
            "/api/properties/bulk-settings/apply", new { propertyIds = new[] { first.Id, second.Id }, field = "checkInFrom", value = "19:00" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Null((await LoadAsync(first.Id)).CheckInFrom);
    }

    [PostgresFact]
    public async Task Bulk_PropertyOfAnotherOrgOrOutOfReach_Is404AndChangesNone()
    {
        var (host, mine) = await HostAsync("scope");
        var (_, foreign) = await HostAsync("scope-other");
        var colleagueId = $"auth0|defaults-colleague-{Guid.NewGuid():N}";
        await factory.SeedMemberAsync(mine.OrgId, colleagueId);
        using var colleague = factory.CreateAuthenticatedClient(colleagueId, "PropertyOwner");

        foreach (var step in new[] { "preview", "apply" })
        {
            var stolen = await host.PostAsJsonAsync($"/api/properties/bulk-settings/{step}", new { propertyIds = new[] { mine.Id, foreign.Id }, field = "cleaningFee", value = "99" });
            var outOfReach = await colleague.PostAsJsonAsync($"/api/properties/bulk-settings/{step}", new { propertyIds = new[] { mine.Id }, field = "cleaningFee", value = "99" });
            Assert.Equal(HttpStatusCode.NotFound, stolen.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, outOfReach.StatusCode);
        }

        Assert.Equal(50m, (await LoadAsync(mine.Id)).CleaningFee);
        Assert.Equal(50m, (await LoadAsync(foreign.Id)).CleaningFee);
    }

    [PostgresTheory]
    [InlineData("nome", "x")]
    [InlineData("cleaningFee", "12,50")]
    [InlineData("cleaningFee", "10001")]
    [InlineData("checkInFrom", "25:00")]
    [InlineData("minNights", "0")]
    [InlineData("weeklyDiscountPercent", "0")]
    public async Task Bulk_UnknownFieldOrInvalidValue_Is422(string field, string value)
    {
        var (host, property) = await HostAsync($"bad-{Guid.NewGuid():N}");

        var response = await host.PostAsJsonAsync("/api/properties/bulk-settings/preview", new { propertyIds = new[] { property.Id }, field, value });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    private async Task<(HttpClient Client, Property Property)> HostAsync(string name)
    {
        var hostId = $"auth0|defaults-{name}-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId);
        return (factory.CreateAuthenticatedClient(hostId, Manager), property);
    }

    private static async Task SaveSheetAsync(HttpClient host)
    {
        var saved = await host.PutAsJsonAsync($"{Defaults}/values", new
        {
            checkInFrom = "15:00",
            checkOutBy = "10:00:00",
            lateArrivalUntil = "22:00",
            damageDeposit = 200,
            cleaningFee = 60,
            cancellationPolicyId = (Guid?)null,
        });
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> SavePricingAsync(HttpClient host)
    {
        var saved = await host.PutAsJsonAsync($"{Defaults}/pricing", new
        {
            minNights = 2,
            weekendSurchargePercent = 10,
            weeklyDiscountPercent = 5,
            monthlyDiscountPercent = 15,
            petFee = 30,
            extraGuestFeePerNight = 15,
        });
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        return await OrgSettingsPanelsFactory.JsonAsync(saved);
    }

    private async Task<Property> CreateAsync(HttpClient host, Dictionary<string, object?> more)
    {
        var body = new Dictionary<string, object?>
        {
            ["name"] = "Casa TEST",
            ["description"] = "Immobile di prova",
            ["address"] = $"Via Prova {Guid.NewGuid():N}",
            ["city"] = "Roma",
            ["postalCode"] = "00100",
            ["bedrooms"] = 1,
            ["bathrooms"] = 1,
            ["maxGuests"] = 4,
            ["nightlyRate"] = 100,
        };
        foreach (var (key, value) in more)
            body[key] = value;
        var response = await host.PostAsJsonAsync("/api/properties", body);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await LoadAsync((await OrgSettingsPanelsFactory.JsonAsync(response)).GetProperty("id").GetGuid());
    }

    private async Task<Property> LoadAsync(Guid id)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Properties
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking().SingleAsync(p => p.Id == id);
    }

    private async Task SetCheckInToAsync(Guid id, TimeOnly time)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Properties
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(p => p.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.CheckInTo, time));
    }

    private async Task<List<(int, decimal)>> DiscountsAsync(Guid propertyId)
    {
        using var scope = factory.Services.CreateScope();
        var rows = await scope.ServiceProvider.GetRequiredService<AppDbContext>().PropertyStayDiscounts
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(d => d.PropertyId == propertyId).OrderBy(d => d.MinNights).ToListAsync();
        return [.. rows.Select(d => (d.MinNights, d.PercentOff))];
    }
}
