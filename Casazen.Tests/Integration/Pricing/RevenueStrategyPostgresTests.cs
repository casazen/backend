using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Pricing;

public class RevenueStrategyPostgresTests(RevenueStrategyPostgresTests.TestApp factory) : IClassFixture<RevenueStrategyPostgresTests.TestApp>
{
    public sealed class TestApp : OrgSettingsPanelsFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Features:RevenueStrategy"] = "true",
                ["Features:Base31Checkout"] = "true",
                ["Features:MessageAssistant"] = "true",
                ["Features:AiTokenCredit"] = "true",
            }));
        }
    }

    private const string Manager = "PropertyOwner,PropertyManager";

    private const string Strategy = "/api/orgs/me/revenue-strategy";

    private const string Periods = Strategy + "/periods";

    [PostgresFact]
    public async Task Get_NothingSaved_AnswersTheDefaultsAndTheHouses()
    {
        var (host, house) = await HostAsync("empty");

        var strategy = await ReadAsync(host);

        Assert.Equal(
            ["priority", "targetOccupancyPercent", "lastMinuteDays", "maxDropPercent", "maxRaisePercent", "minNightsAtLeast", "minNightsAtMost", "updatedAt", "updatedBy", "houses", "periods"],
            strategy.EnumerateObject().Select(field => field.Name));
        Assert.Equal("balanced", strategy.GetProperty("priority").GetString());
        Assert.All(strategy.EnumerateObject().Skip(1).Take(8), field => Assert.Equal(JsonValueKind.Null, field.Value.ValueKind));
        Assert.Empty(strategy.GetProperty("periods").EnumerateArray());
        var row = Assert.Single(strategy.GetProperty("houses").EnumerateArray());
        Assert.Equal(["propertyId", "name", "code", "nightlyRate", "currency", "priceFloor", "priceCeiling"], row.EnumerateObject().Select(field => field.Name));
        Assert.Equal((house.Id, house.Name, 100m, "EUR"), (row.GetProperty("propertyId").GetGuid(), row.GetProperty("name").GetString(), row.GetProperty("nightlyRate").GetDecimal(), row.GetProperty("currency").GetString()));
        Assert.All(new[] { "code", "priceFloor", "priceCeiling" }, field => Assert.Equal(JsonValueKind.Null, row.GetProperty(field).ValueKind));
    }

    [PostgresFact]
    public async Task Put_SavesTheValuesAndOnlyTheHousesItNames()
    {
        var (host, first) = await HostAsync("save");
        var second = await AddHouseAsync(first, "Casa Zeta TEST", house => house.ShortCode = "ZET");

        await SavedAsync(host.PutAsJsonAsync(Strategy, Values(new { propertyId = first.Id, priceFloor = 90m, priceCeiling = 200m }, new { propertyId = second.Id, priceFloor = 50.555m, priceCeiling = (decimal?)null })));
        var saved = await SavedAsync(host.PutAsJsonAsync(Strategy, Values(new { propertyId = first.Id, priceFloor = (decimal?)null, priceCeiling = (decimal?)null })));

        Assert.Equal("fill", saved.GetProperty("priority").GetString());
        Assert.Equal(
            [70, 7, 20, 30, 1, 7],
            new[] { "targetOccupancyPercent", "lastMinuteDays", "maxDropPercent", "maxRaisePercent", "minNightsAtLeast", "minNightsAtMost" }.Select(field => saved.GetProperty(field).GetInt32()));
        Assert.NotEqual(JsonValueKind.Null, saved.GetProperty("updatedAt").ValueKind);
        Assert.Equal("Test O.", saved.GetProperty("updatedBy").GetProperty("displayName").GetString());
        Assert.Equal((null, null), LimitOf(saved, first.Id));
        Assert.Equal((50.56m, null), LimitOf(saved, second.Id));
        Assert.Equal(saved.GetRawText(), (await ReadAsync(host)).GetRawText());
        using var scope = factory.Services.CreateScope();
        Assert.Equal([second.Id], await Db(scope).PropertyRevenueLimits.IgnoreQueryFilters().Where(l => l.OrgId == first.OrgId).Select(l => l.PropertyId).ToListAsync());
    }

    [PostgresFact]
    public async Task Put_WithoutHouses_LeavesTheirLimits()
    {
        var (host, house) = await HostAsync("nohouses");
        await SavedAsync(host.PutAsJsonAsync(Strategy, Values(new { propertyId = house.Id, priceFloor = 90m, priceCeiling = 200m })));

        var saved = await SavedAsync(host.PutAsJsonAsync(Strategy, new { priority = "price" }));

        Assert.Equal("price", saved.GetProperty("priority").GetString());
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("maxDropPercent").ValueKind);
        Assert.Equal((90m, 200m), LimitOf(saved, house.Id));
    }

    [PostgresFact]
    public async Task Put_HouseOfAnotherOrganization_IsNotFoundAndNothingIsSaved()
    {
        var (host, house) = await HostAsync("foreign");
        var (_, foreign) = await HostAsync("foreign-other");

        var answer = await host.PutAsJsonAsync(Strategy, Values(new { propertyId = house.Id, priceFloor = 90m }, new { propertyId = foreign.Id, priceFloor = 90m }));
        var period = await host.PostAsJsonAsync(Periods, Period("Fiera TEST", foreign.Id));

        await AssertProblemAsync(answer, HttpStatusCode.NotFound, "property_not_found", "Immobile non trovato");
        await AssertProblemAsync(period, HttpStatusCode.NotFound, "property_not_found", "Immobile non trovato");
        var after = await ReadAsync(host);
        Assert.Equal(JsonValueKind.Null, after.GetProperty("updatedAt").ValueKind);
        Assert.Equal((null, null), LimitOf(after, house.Id));
        Assert.Empty(after.GetProperty("periods").EnumerateArray());
    }

    [PostgresFact]
    public async Task Put_WrongValues_SayWhyInTheLanguageOfTheReaderAndSaveNothing()
    {
        var (host, house) = await HostAsync("wrong");

        await AssertProblemAsync(
            await host.PutAsJsonAsync(Strategy, new { priority = "balanced", targetOccupancyPercent = 5 }), HttpStatusCode.UnprocessableEntity, "revenue_strategy_out_of_range", "Tra 10 e 100.");
        await AssertProblemAsync(
            await host.PutAsJsonAsync(Strategy, new { priority = "balanced", minNightsAtLeast = 5, minNightsAtMost = 2 }),
            HttpStatusCode.UnprocessableEntity, "revenue_strategy_min_nights_reversed", "Il primo numero supera il secondo.");
        var reversed = await AssertProblemAsync(
            await host.PutAsJsonAsync(Strategy, Values(new { propertyId = house.Id, priceFloor = 200m, priceCeiling = 100m })),
            HttpStatusCode.UnprocessableEntity, "revenue_strategy_floor_over_ceiling", "Il minimo supera il massimo.");
        Assert.Equal(("priceFloor", house.Id), (reversed.GetProperty("field").GetString(), reversed.GetProperty("propertyId").GetGuid()));
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PutAsJsonAsync(Strategy, new { targetOccupancyPercent = 70 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PutAsJsonAsync(Strategy, new { priority = "greedy" })).StatusCode);

        host.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        await AssertProblemAsync(
            await host.PutAsJsonAsync(Strategy, new { priority = "balanced", maxDropPercent = 95 }), HttpStatusCode.UnprocessableEntity, "revenue_strategy_out_of_range", "Between 1 and 90.");
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(host)).GetProperty("updatedAt").ValueKind);
    }

    [PostgresFact]
    public async Task Periods_AreAddedChangedAndRemoved()
    {
        var (host, first) = await HostAsync("periods");
        var second = await AddHouseAsync(first, "Casa Zeta TEST");

        await SavedAsync(host.PostAsJsonAsync(Periods, new { name = " Novembre TEST ", from = "2027-11-03", to = "2027-11-30", demand = "low", propertyIds = (Guid[]?)null }));
        var added = await SavedAsync(host.PostAsJsonAsync(Periods, Period("Sagra TEST", first.Id, second.Id)));

        var rows = added.GetProperty("periods").EnumerateArray().ToList();
        Assert.Equal(["Sagra TEST", "Novembre TEST"], rows.Select(row => row.GetProperty("name").GetString()));
        Assert.Equal(["id", "name", "from", "to", "demand", "propertyIds"], rows[0].EnumerateObject().Select(field => field.Name));
        Assert.Equal(("2027-06-20", "2027-06-24", "high"), (rows[0].GetProperty("from").GetString(), rows[0].GetProperty("to").GetString(), rows[0].GetProperty("demand").GetString()));
        Assert.Equal(new[] { first.Id, second.Id }.Order(), HousesOf(rows[0]).Order());
        Assert.Equal(("low", JsonValueKind.Null), (rows[1].GetProperty("demand").GetString(), rows[1].GetProperty("propertyIds").ValueKind));
        Assert.NotEqual(JsonValueKind.Null, added.GetProperty("updatedAt").ValueKind);

        var id = rows[0].GetProperty("id").GetGuid();
        var changed = await SavedAsync(host.PutAsJsonAsync($"{Periods}/{id}", Period("Fiera TEST", second.Id)));
        var fair = changed.GetProperty("periods")[0];
        Assert.Equal((id, "Fiera TEST"), (fair.GetProperty("id").GetGuid(), fair.GetProperty("name").GetString()));
        Assert.Equal([second.Id], HousesOf(fair));

        var everywhere = await SavedAsync(host.PutAsJsonAsync($"{Periods}/{id}", new { name = "Fiera TEST", from = "2027-06-20", to = "2027-06-24", demand = "high" }));
        Assert.Equal(JsonValueKind.Null, everywhere.GetProperty("periods")[0].GetProperty("propertyIds").ValueKind);

        var removed = await SavedAsync(host.DeleteAsync($"{Periods}/{id}"));
        Assert.Equal("Novembre TEST", Assert.Single(removed.GetProperty("periods").EnumerateArray()).GetProperty("name").GetString());
        await AssertProblemAsync(await host.DeleteAsync($"{Periods}/{id}"), HttpStatusCode.NotFound, "revenue_period_not_found", "Periodo non trovato.");
    }

    [PostgresFact]
    public async Task Periods_WrongOnes_AreRefusedEachWithItsReason()
    {
        var (host, _) = await HostAsync("wrong-periods");
        async Task RefusedAsync(object period, string code, string message) =>
            await AssertProblemAsync(await host.PostAsJsonAsync(Periods, period), HttpStatusCode.UnprocessableEntity, code, message);

        await RefusedAsync(new { name = " ", from = "2027-06-20", to = "2027-06-24", demand = "high" }, "revenue_period_name_missing", "Scrivi un nome.");
        await RefusedAsync(new { name = new string('a', 81), from = "2027-06-20", to = "2027-06-24", demand = "high" }, "revenue_period_name_too_long", "Al massimo 80 caratteri.");
        await RefusedAsync(new { name = "Fiera TEST", from = "2027-06-20", to = "2027-06-19", demand = "high" }, "revenue_period_reversed", "La fine viene prima dell'inizio.");
        await RefusedAsync(new { name = "Fiera TEST", from = "2027-01-01", to = "2028-01-02", demand = "high" }, "revenue_period_too_long", "Al massimo 366 giorni.");
        await RefusedAsync(Period("Fiera TEST"), "revenue_period_houses_missing", "Scegli almeno un immobile.");
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PostAsJsonAsync(Periods, new { name = "Fiera TEST", demand = "high" })).StatusCode);
        Assert.Empty((await ReadAsync(host)).GetProperty("periods").EnumerateArray());
    }

    [PostgresFact]
    public async Task Periods_TheSixtyFirst_IsRefused()
    {
        var (host, house) = await HostAsync("sixty");
        using (var scope = factory.Services.CreateScope())
        {
            var db = Db(scope);
            db.RevenuePeriods.AddRange(Enumerable.Range(0, 60).Select(index => new Casazen.Core.Pricing.Entities.RevenuePeriod
            {
                OrgId = house.OrgId,
                Name = $"Periodo {index} TEST",
                FromDate = new DateOnly(2027, 1, 1),
                ToDate = new DateOnly(2027, 1, 2),
            }));
            await db.SaveChangesAsync();
        }

        await AssertProblemAsync(
            await host.PostAsJsonAsync(Periods, Period("Fiera TEST", house.Id)), HttpStatusCode.UnprocessableEntity, "revenue_period_too_many", "Hai già 60 periodi: eliminane uno.");
        Assert.Equal(60, (await ReadAsync(host)).GetProperty("periods").GetArrayLength());
    }

    [PostgresFact]
    public async Task Periods_AddedTogetherWithOnePlaceLeft_OnlyOneIsSaved()
    {
        var (host, house) = await HostAsync("last-place");
        using (var scope = factory.Services.CreateScope())
        {
            var db = Db(scope);
            db.RevenuePeriods.AddRange(Enumerable.Range(0, 59).Select(index => new Casazen.Core.Pricing.Entities.RevenuePeriod
            {
                OrgId = house.OrgId,
                Name = $"Periodo {index} TEST",
                FromDate = new DateOnly(2027, 1, 1),
                ToDate = new DateOnly(2027, 1, 2),
            }));
            await db.SaveChangesAsync();
        }

        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => host.PostAsJsonAsync(Periods, Period("Fiera TEST", house.Id))));

        Assert.Single(answers, answer => answer.StatusCode == HttpStatusCode.OK);
        Assert.Equal(3, answers.Count(answer => answer.StatusCode == HttpStatusCode.UnprocessableEntity));
        Assert.Equal(60, (await ReadAsync(host)).GetProperty("periods").GetArrayLength());
    }

    [PostgresFact]
    public async Task Put_FirstSavesMadeTogether_AreAllAcceptedAndLeaveOneRow()
    {
        var (host, house) = await HostAsync("together");

        var answers = await Task.WhenAll(Enumerable.Range(1, 4).Select(index => host.PutAsJsonAsync(Strategy, Values(new { propertyId = house.Id, priceFloor = index * 10m, priceCeiling = 200m }))));

        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.OK, answer.StatusCode));
        using var scope = factory.Services.CreateScope();
        Assert.Equal(1, await Db(scope).OrgRevenueStrategies.IgnoreQueryFilters().CountAsync(s => s.OrgId == house.OrgId));
        Assert.Equal(1, await Db(scope).PropertyRevenueLimits.IgnoreQueryFilters().CountAsync(l => l.PropertyId == house.Id));
    }

    [PostgresFact]
    public async Task DeletedHouse_WhileItsLimitsAreBeingSaved_KeepsNone()
    {
        var (host, first) = await HostAsync("delete-race");
        var second = await AddHouseAsync(first, "Casa Zeta TEST");
        Task<HttpResponseMessage> deletion;
        using (var scope = factory.Services.CreateScope())
        {
            var db = Db(scope);
            await using var save = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
                db, CancellationToken.None, (PostgresAdvisoryLocks.Scope.OrgRevenueStrategy, first.OrgId.ToString("N")));
            deletion = host.DeleteAsync($"/api/properties/{second.Id}");
            await Task.WhenAny(deletion, Task.Delay(TimeSpan.FromSeconds(3)));
            db.PropertyRevenueLimits.Add(new Casazen.Core.Pricing.Entities.PropertyRevenueLimit { OrgId = first.OrgId, PropertyId = second.Id, PriceFloor = 90m });
            await db.SaveChangesAsync();
            await save!.CommitAsync();
        }

        Assert.True((await deletion).IsSuccessStatusCode);
        using var after = factory.Services.CreateScope();
        Assert.False(await Db(after).PropertyRevenueLimits.IgnoreQueryFilters().AnyAsync(l => l.PropertyId == second.Id));
    }

    [PostgresFact]
    public async Task DeletedHouse_LosesItsLimitsAndItsPlaceInThePeriods()
    {
        var (host, first) = await HostAsync("deleted");
        var second = await AddHouseAsync(first, "Casa Zeta TEST");
        await SavedAsync(host.PutAsJsonAsync(Strategy, Values(new { propertyId = first.Id, priceFloor = 90m }, new { propertyId = second.Id, priceFloor = 90m })));
        await SavedAsync(host.PostAsJsonAsync(Periods, Period("Tutte e due TEST", first.Id, second.Id)));
        await SavedAsync(host.PostAsJsonAsync(Periods, Period("Una sola TEST", second.Id)));

        Assert.True((await host.DeleteAsync($"/api/properties/{second.Id}")).IsSuccessStatusCode);

        var after = await ReadAsync(host);
        Assert.Equal([first.Id], after.GetProperty("houses").EnumerateArray().Select(row => row.GetProperty("propertyId").GetGuid()));
        var periods = after.GetProperty("periods").EnumerateArray().ToDictionary(row => row.GetProperty("name").GetString()!, HousesOf);
        Assert.Equal([first.Id], periods["Tutte e due TEST"]);
        Assert.Empty(periods["Una sola TEST"]);
        using var scope = factory.Services.CreateScope();
        Assert.False(await Db(scope).PropertyRevenueLimits.IgnoreQueryFilters().AnyAsync(l => l.PropertyId == second.Id));
        Assert.False(await Db(scope).RevenuePeriodProperties.IgnoreQueryFilters().AnyAsync(l => l.PropertyId == second.Id));
        Assert.Null((await LimitsAsync(first.OrgId)).DemandOf(second.Id, new DateOnly(2027, 6, 21)));
    }

    [PostgresFact]
    public async Task Houses_ArchivedAndMonthlyOnes_AreNotListedAndTakeNoLimit()
    {
        var (host, first) = await HostAsync("listed");
        var archived = await AddHouseAsync(first, "Casa Archiviata TEST", house => house.ArchivedAt = DateTime.UtcNow);
        var monthly = await AddHouseAsync(first, "Casa Mensile TEST", house => house.RentalMode = RentalMode.Long);

        Assert.Equal([first.Id], (await ReadAsync(host)).GetProperty("houses").EnumerateArray().Select(row => row.GetProperty("propertyId").GetGuid()));
        foreach (var hidden in new[] { archived, monthly })
            Assert.Equal(HttpStatusCode.NotFound, (await host.PutAsJsonAsync(Strategy, Values(new { propertyId = hidden.Id, priceFloor = 90m }))).StatusCode);
    }

    [PostgresFact]
    public async Task Period_ChangedWhileAHouseIsArchived_CoversItAgainWhenItComesBack()
    {
        var (host, first) = await HostAsync("archived");
        var second = await AddHouseAsync(first, "Casa Zeta TEST");
        var added = await SavedAsync(host.PostAsJsonAsync(Periods, Period("Sagra TEST", first.Id, second.Id)));
        var id = added.GetProperty("periods")[0].GetProperty("id").GetGuid();
        await ArchiveAsync(second.Id, DateTime.UtcNow);

        var renamed = await SavedAsync(host.PutAsJsonAsync($"{Periods}/{id}", Period("Fiera TEST", first.Id)));
        Assert.Equal([first.Id], HousesOf(renamed.GetProperty("periods")[0]));

        await ArchiveAsync(second.Id, null);
        Assert.Equal(new[] { first.Id, second.Id }.Order(), HousesOf((await ReadAsync(host)).GetProperty("periods")[0]).Order());

        async Task ArchiveAsync(Guid house, DateTime? at)
        {
            using var scope = factory.Services.CreateScope();
            await Db(scope).Properties.IgnoreQueryFilters().Where(row => row.Id == house).ExecuteUpdateAsync(set => set.SetProperty(row => row.ArchivedAt, at));
        }
    }

    [PostgresFact]
    public async Task Organizations_NeverSeeOrChangeEachOther()
    {
        var (host, house) = await HostAsync("org-a");
        var (other, _) = await HostAsync("org-b");
        await SavedAsync(host.PutAsJsonAsync(Strategy, Values(new { propertyId = house.Id, priceFloor = 90m })));
        var mine = await SavedAsync(host.PostAsJsonAsync(Periods, Period("Fiera TEST", house.Id)));
        var id = mine.GetProperty("periods")[0].GetProperty("id").GetGuid();

        var theirs = await ReadAsync(other);
        Assert.Equal(("balanced", JsonValueKind.Null), (theirs.GetProperty("priority").GetString(), theirs.GetProperty("updatedAt").ValueKind));
        Assert.Empty(theirs.GetProperty("periods").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsJsonAsync($"{Periods}/{id}", new { name = "Presa TEST", from = "2027-06-20", to = "2027-06-24", demand = "low" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"{Periods}/{id}")).StatusCode);
        Assert.Equal(mine.GetRawText(), (await ReadAsync(host)).GetRawText());
    }

    [PostgresFact]
    public async Task Colleague_WhoIsNotAnAdministrator_IsRefusedEverywhere()
    {
        var (host, house) = await HostAsync("admin");
        var added = await SavedAsync(host.PostAsJsonAsync(Periods, Period("Fiera TEST", house.Id)));
        var id = added.GetProperty("periods")[0].GetProperty("id").GetGuid();
        var colleagueId = $"auth0|revenue-colleague-{Guid.NewGuid():N}";
        await factory.SeedMemberAsync(house.OrgId, colleagueId);
        using (var scope = factory.Services.CreateScope())
        {
            var db = Db(scope);
            db.OrgMembers.Add(new OrgMember { OrgId = house.OrgId, UserId = colleagueId, Role = OrgRole.Collaborator });
            await db.SaveChangesAsync();
        }

        using var colleague = factory.CreateAuthenticatedClient(colleagueId, "PropertyOwner");

        foreach (var answer in new[]
        {
            await colleague.GetAsync(Strategy),
            await colleague.PutAsJsonAsync(Strategy, Values()),
            await colleague.PostAsJsonAsync(Periods, Period("Mia TEST", house.Id)),
            await colleague.PutAsJsonAsync($"{Periods}/{id}", Period("Mia TEST", house.Id)),
            await colleague.DeleteAsync($"{Periods}/{id}"),
        })
        {
            Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        }

        Assert.Equal(added.GetRawText(), (await ReadAsync(host)).GetRawText());
    }

    [PostgresFact]
    public async Task Organization_WithoutTheAiModule_IsToldWhichModuleIsMissing()
    {
        var (host, house) = await HostAsync("module");
        async Task PaysForAsync(string addons)
        {
            using var scope = factory.Services.CreateScope();
            var db = Db(scope);
            var org = (await db.Orgs.FindAsync(house.OrgId))!;
            org.CommercialCatalog = CommercialCatalogs.Base31;
            org.PlanTier = PlanTier.Starter;
            org.SubscriptionId = $"sub_{org.Id:N}";
            org.StripeCustomerId = $"cus_{org.Id:N}";
            org.SubscriptionStatus = SubscriptionStatus.Active;
            org.CommercialPaymentConfirmed = true;
            org.CommercialRoomAllowance = 5;
            org.CommercialPaidAddonsJson = addons;
            await db.SaveChangesAsync();
        }

        await PaysForAsync("[]");
        foreach (var answer in new[] { await host.GetAsync(Strategy), await host.PutAsJsonAsync(Strategy, Values()), await host.PostAsJsonAsync(Periods, Period("Fiera TEST", house.Id)) })
        {
            Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
            var problem = await OrgSettingsPanelsFactory.JsonAsync(answer);
            Assert.Equal(("commercial_module_required", "ai"), (problem.GetProperty("code").GetString(), problem.GetProperty("module").GetString()));
        }

        await PaysForAsync("""["ai"]""");
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(host)).GetProperty("updatedAt").ValueKind);
    }

    [PostgresFact]
    public async Task GetLimits_GivesTheAgentsWhatThePageSaved()
    {
        var (host, house) = await HostAsync("limits");
        Assert.False((await LimitsAsync(house.OrgId)).IsSet);
        await SavedAsync(host.PutAsJsonAsync(Strategy, Values(new { propertyId = house.Id, priceFloor = 85m, priceCeiling = 120m })));
        await SavedAsync(host.PostAsJsonAsync(Periods, Period("Fiera TEST", house.Id)));

        var limits = await LimitsAsync(house.OrgId);

        Assert.True(limits.IsSet);
        Assert.Equal(new RevenueStrategyValues(RevenuePriority.Fill, 70, 7, 20, 30, 1, 7), limits.Values);
        Assert.Equal((85m, true), (limits.HoldPrice(house.Id, 100m, 50m, 100m).Price, limits.HoldPrice(house.Id, 100m, 50m, 100m).Limited));
        Assert.Equal(120m, limits.HoldPrice(house.Id, 100m, 150m, 100m).Price);
        Assert.Equal(RevenueDemand.High, limits.DemandOf(house.Id, new DateOnly(2027, 6, 24)));
        Assert.Equal(["Fiera TEST"], limits.PeriodsTouching([house.Id], new DateOnly(2027, 6, 1), new DateOnly(2027, 6, 30)).Select(period => period.Name));
    }

    private async Task<Casazen.Core.Pricing.Services.RevenueLimits> LimitsAsync(Guid orgId)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IRevenueStrategyService>().GetLimitsAsync(orgId);
    }

    private async Task<(HttpClient Host, Property House)> HostAsync(string name)
    {
        var hostId = $"auth0|revenue-{name}-{Guid.NewGuid():N}";
        var house = await factory.SeedPropertyAsync(hostId);
        return (factory.CreateAuthenticatedClient(hostId, Manager), house);
    }

    private async Task<Property> AddHouseAsync(Property like, string name, Action<Property>? change = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = Db(scope);
        var house = new Property
        {
            OrgId = like.OrgId,
            OwnerId = like.OwnerId,
            Name = name,
            Slug = $"zeta-{Guid.NewGuid():N}",
            Address = $"Via di Prova {name}",
            City = like.City,
            PostalCode = like.PostalCode,
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 2,
            NightlyRate = 80m,
            IsActive = true,
        };
        change?.Invoke(house);
        db.Properties.Add(house);
        await db.SaveChangesAsync();
        return house;
    }

    private static object Values(params object[] houses) => new
    {
        priority = "fill",
        targetOccupancyPercent = 70,
        lastMinuteDays = 7,
        maxDropPercent = 20,
        maxRaisePercent = 30,
        minNightsAtLeast = 1,
        minNightsAtMost = 7,
        houses,
    };

    private static object Period(string name, params Guid[] propertyIds) => new { name, from = "2027-06-20", to = "2027-06-24", demand = "high", propertyIds };

    private static (decimal? Floor, decimal? Ceiling) LimitOf(JsonElement strategy, Guid propertyId)
    {
        var house = strategy.GetProperty("houses").EnumerateArray().Single(row => row.GetProperty("propertyId").GetGuid() == propertyId);
        return (house.GetProperty("priceFloor").Deserialize<decimal?>(), house.GetProperty("priceCeiling").Deserialize<decimal?>());
    }

    private static List<Guid> HousesOf(JsonElement period) => [.. period.GetProperty("propertyIds").EnumerateArray().Select(id => id.GetGuid())];

    private static Task<JsonElement> ReadAsync(HttpClient client) => client.GetFromJsonAsync<JsonElement>(Strategy);

    private static async Task<JsonElement> SavedAsync(Task<HttpResponseMessage> request)
    {
        var answer = await request;
        Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{answer.StatusCode}: {await answer.Content.ReadAsStringAsync()}");
        return await OrgSettingsPanelsFactory.JsonAsync(answer);
    }

    private static async Task<JsonElement> AssertProblemAsync(HttpResponseMessage answer, HttpStatusCode status, string code, string detail)
    {
        Assert.Equal(status, answer.StatusCode);
        var problem = await OrgSettingsPanelsFactory.JsonAsync(answer);
        Assert.Equal((code, detail), (problem.GetProperty("code").GetString(), problem.GetProperty("detail").GetString()));
        return problem;
    }

    private static AppDbContext Db(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<AppDbContext>();
}

public class RevenueStrategyFlagOffPostgresTests(OrgSettingsPanelsFactory factory) : IClassFixture<OrgSettingsPanelsFactory>
{
    [PostgresFact]
    public async Task FlagOff_ThePageIsNotThereAndNothingLimitsTheAgents()
    {
        var hostId = $"auth0|revenue-off-{Guid.NewGuid():N}";
        var house = await factory.SeedPropertyAsync(hostId);
        using var host = factory.CreateAuthenticatedClient(hostId, "PropertyOwner,PropertyManager");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.OrgRevenueStrategies.Add(new Casazen.Core.Pricing.Entities.OrgRevenueStrategy { OrgId = house.OrgId, MaxDropPercent = 10 });
        await db.SaveChangesAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("/api/orgs/me/revenue-strategy")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.PutAsJsonAsync("/api/orgs/me/revenue-strategy", new { priority = "fill" })).StatusCode);
        Assert.False((await host.GetFromJsonAsync<JsonElement>("/api/public/features")).GetProperty("revenueStrategy").GetBoolean());
        Assert.False((await scope.ServiceProvider.GetRequiredService<IRevenueStrategyService>().GetLimitsAsync(house.OrgId)).IsSet);
    }
}
