using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Casazen.Tests.Integration.ServiceRequests;

public sealed class SupplierRatingsFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:SupplierRatings"] = "true" }));
    }
}

public class InterventionRatingPostgresTests(SupplierRatingsFactory factory, CasazenWebApplicationFactory flagOff)
    : IClassFixture<SupplierRatingsFactory>, IClassFixture<CasazenWebApplicationFactory>
{
    [PostgresFact]
    public async Task Rate_ACompletedRequest_KeepsTheLastVote_AndOnlyTheHostReadsIt()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await CompletedAsync(factory, world);
        using var host = factory.Host(world);

        var first = await RateAsync(host, id, 3);
        var second = await RateAsync(host, id, 5);

        Assert.True(first.StatusCode == HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        Assert.Equal(5, (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hostRating").GetInt32());
        var stored = await factory.LoadRequestAsync(id);
        Assert.Equal(5, stored.HostRating);
        Assert.NotNull(stored.HostRatedAt);

        using var supplier = factory.Supplier(world);
        var seen = await supplier.GetFromJsonAsync<JsonElement>($"/api/service-requests/{id}");
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("hostRating").ValueKind);
        Assert.NotEqual(HttpStatusCode.OK, (await RateAsync(supplier, id, 5)).StatusCode);
    }

    [PostgresTheory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(null)]
    public async Task Rate_OutOfOneToFive_IsAValidationError(int? rating)
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await CompletedAsync(factory, world);
        using var host = factory.Host(world);

        var response = await RateAsync(host, id, rating);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("validation_error", await response.Content.ReadAsStringAsync());
        Assert.Null((await factory.LoadRequestAsync(id)).HostRating);
    }

    [PostgresFact]
    public async Task Rate_ARequestNotDoneYet_IsRefused()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await factory.CreateRequestAsync(world, ServiceRequestWorlds.Slot());
        using var host = factory.Host(world);

        var response = await RateAsync(host, id, 5);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains(ServiceRequestInterventionErrors.RatingNotAllowed, await response.Content.ReadAsStringAsync());
        Assert.Null((await factory.LoadRequestAsync(id)).HostRating);
    }

    [PostgresFact]
    public async Task Rate_ByAHostOfAnotherOrg_IsNotFound()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await CompletedAsync(factory, world);
        var strangerId = $"auth0|rating-stranger-{Guid.NewGuid():N}";
        await factory.SeedOrgForOwnerAsync(strangerId);
        using var stranger = factory.CreateAuthenticatedClient(strangerId, "PropertyOwner");

        Assert.Equal(HttpStatusCode.NotFound, (await RateAsync(stranger, id, 1)).StatusCode);
        Assert.Null((await factory.LoadRequestAsync(id)).HostRating);
    }

    [PostgresFact]
    public async Task Suppliers_ShowTheMeanAndTheNumberOfTheVotes_AndNothingWithoutVotes()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var ids = new[] { await CompletedAsync(factory, world, DayOfWeek.Tuesday), await CompletedAsync(factory, world, DayOfWeek.Wednesday), await CompletedAsync(factory, world, DayOfWeek.Thursday) };
        using var host = factory.Host(world);

        Assert.False((await SupplierAsync(host, world)).TryGetProperty("rating", out _));

        await RateAsync(host, ids[0], 5);
        await RateAsync(host, ids[1], 4);
        await RateAsync(host, ids[2], 5);

        var supplier = await SupplierAsync(host, world);
        Assert.Equal(4.7m, supplier.GetProperty("rating").GetDecimal());
        Assert.Equal(3, supplier.GetProperty("ratingCount").GetInt32());
    }

    [PostgresFact]
    public async Task Database_RefusesAVoteOutOfTheScale()
    {
        var world = await ServiceRequestWorlds.SeedAsync(factory);
        var id = await CompletedAsync(factory, world);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"ServiceRequests\" SET \"HostRating\" = 6 WHERE \"Id\" = {id}"));
        Assert.Equal("CK_ServiceRequests_HostRating", error.ConstraintName);
    }

    [PostgresFact]
    public async Task FlagOff_TheVoteIsNotFound_AndTheSuppliersHaveNoRating()
    {
        var world = await ServiceRequestWorlds.SeedAsync(flagOff);
        var id = await CompletedAsync(flagOff, world);
        await flagOff.ChangeRequestAsync(id, r =>
        {
            r.HostRating = 5;
            r.HostRatedAt = DateTime.UtcNow;
        });
        using var host = flagOff.Host(world);

        Assert.Equal(HttpStatusCode.NotFound, (await RateAsync(host, id, 5)).StatusCode);
        Assert.False((await SupplierAsync(host, world)).TryGetProperty("rating", out _));
    }

    private static Task<HttpResponseMessage> RateAsync(HttpClient client, Guid id, int? rating) =>
        client.PutAsJsonAsync($"/api/service-requests/{id}/rating", new { rating });

    private static async Task<Guid> CompletedAsync(CasazenWebApplicationFactory app, ServiceRequestWorld world, DayOfWeek day = DayOfWeek.Tuesday)
    {
        var id = await app.CreateRequestAsync(world, ServiceRequestWorlds.Slot(day: day));
        await app.ChangeRequestAsync(id, r =>
        {
            r.Status = ServiceRequestStatus.Completato;
            r.CompletedAt = DateTime.UtcNow;
        });
        return id;
    }

    private static async Task<JsonElement> SupplierAsync(HttpClient host, ServiceRequestWorld world)
    {
        var body = await host.GetFromJsonAsync<JsonElement>($"/api/suppliers?propertyId={world.PropertyId}&includeTrusted=true");
        return body.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("orgId").GetGuid() == world.SupplierOrgId);
    }
}
