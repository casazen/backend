using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.ServiceRequests;

public sealed class ServiceRequestWithoutPropertyFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:ServiceRequestWithoutProperty"] = "true" }));
    }
}

// Over the real pipeline and PostgreSQL: the check constraint of the context, the encrypted column, the scope of the lists and the
// authorization of an org-level request are proved together.
public class ServiceRequestWithoutPropertyPostgresTests(ServiceRequestWithoutPropertyFactory factory)
    : IClassFixture<ServiceRequestWithoutPropertyFactory>
{
    private const string MeetingPoint = "Piazza del Duomo, davanti alla fontana";

    [PostgresFact]
    public async Task Create_WithoutProperty_IsAnOrgLevelRequest_SeenByTheOrgAndByTheSupplier_NeverByALimitedMemberOrAnotherOrg()
    {
        var world = await SeedAsync();
        using var owner = factory.CreateAuthenticatedClient(world.OwnerId, roles: "PropertyOwner");

        var response = await owner.PostAsJsonAsync("/api/service-requests", Body(world, location: $" {MeetingPoint} "));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        var created = JsonSerializer.Deserialize<JsonElement>(text);
        var id = created.GetProperty("id").GetGuid();
        Assert.Equal(JsonValueKind.Null, created.GetProperty("propertyId").ValueKind);
        Assert.Equal(JsonValueKind.Null, created.GetProperty("propertyName").ValueKind);
        Assert.Equal(MeetingPoint, created.GetProperty("location").GetString());

        var saved = await factory.LoadRequestAsync(id);
        Assert.Null(saved.PropertyId);
        Assert.Equal(MeetingPoint, saved.Location);
        Assert.Equal(10m, saved.HostSurchargePercent);
        Assert.Equal("EUR", saved.Currency);

        var detail = await owner.GetFromJsonAsync<JsonElement>($"/api/service-requests/{id}");
        Assert.Equal(MeetingPoint, detail.GetProperty("location").GetString());
        var list = await owner.GetFromJsonAsync<JsonElement>("/api/service-requests");
        var row = Assert.Single(list.GetProperty("items").EnumerateArray(), r => r.GetProperty("id").GetGuid() == id);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("propertyId").ValueKind);

        using (var supplier = factory.CreateAuthenticatedClient(world.SupplierUserId, "Supplier"))
        {
            var inbox = await supplier.GetFromJsonAsync<JsonElement>($"/api/supplier/inbox/{id}");
            Assert.Equal(MeetingPoint, inbox.GetProperty("location").GetString());
            Assert.Equal(JsonValueKind.Null, inbox.GetProperty("propertyId").ValueKind);
            Assert.Equal(string.Empty, inbox.GetProperty("city").GetString());
            Assert.Equal(JsonValueKind.Null, inbox.GetProperty("postalCode").ValueKind);
        }

        await ScheduleTodayAsync(id);
        var ownerDay = await owner.GetFromJsonAsync<JsonElement>("/api/dashboard/today");
        var ofToday = Assert.Single(ownerDay.GetProperty("services").GetProperty("items").EnumerateArray(), s => s.GetProperty("id").GetGuid() == id);
        Assert.Equal(JsonValueKind.Null, ofToday.GetProperty("propertyId").ValueKind);
        Assert.Equal(JsonValueKind.Null, ofToday.GetProperty("propertyName").ValueKind);
        Assert.Equal(MeetingPoint, ofToday.GetProperty("location").GetString());

        using (var collaborator = factory.CreateAuthenticatedClient(world.CollaboratorId))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await collaborator.PostAsJsonAsync("/api/service-requests", Body(world))).StatusCode);
            var refused = await collaborator.GetAsync($"/api/service-requests/{id}");
            Assert.True(refused.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden, $"answered {(int)refused.StatusCode}");
            var limitedList = await collaborator.GetFromJsonAsync<JsonElement>("/api/service-requests");
            Assert.DoesNotContain(limitedList.GetProperty("items").EnumerateArray(), r => r.GetProperty("id").GetGuid() == id);
            var limitedDay = await collaborator.GetFromJsonAsync<JsonElement>("/api/dashboard/today");
            Assert.DoesNotContain(limitedDay.GetProperty("services").GetProperty("items").EnumerateArray(), s => s.GetProperty("id").GetGuid() == id);
            var limitedCancel = await collaborator.PostAsJsonAsync($"/api/service-requests/{id}/cancel", new { reason = "Non serve più" });
            Assert.True(limitedCancel.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden, $"answered {(int)limitedCancel.StatusCode}");
        }

        var stranger = $"auth0|no-property-stranger-{Guid.NewGuid():N}";
        await factory.SeedOrgForOwnerAsync(stranger);
        using (var other = factory.CreateAuthenticatedClient(stranger, roles: "PropertyOwner"))
        {
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/service-requests/{id}")).StatusCode);
            var otherList = await other.GetFromJsonAsync<JsonElement>("/api/service-requests");
            Assert.DoesNotContain(otherList.GetProperty("items").EnumerateArray(), r => r.GetProperty("id").GetGuid() == id);
            var otherDay = await other.GetFromJsonAsync<JsonElement>("/api/dashboard/today");
            Assert.DoesNotContain(otherDay.GetProperty("services").GetProperty("items").EnumerateArray(), s => s.GetProperty("id").GetGuid() == id);
            Assert.Equal(
                HttpStatusCode.NotFound,
                (await other.PostAsJsonAsync($"/api/service-requests/{id}/cancel", new { reason = "Non serve più" })).StatusCode);
        }

        Assert.Equal(ServiceRequestStatus.Richiesto, (await factory.LoadRequestAsync(id)).Status);
    }

    [PostgresFact]
    public async Task TheCatalogOfASupplier_WithoutProperty_IsReadForTheWholeOrg_AndRefusedToAMemberLimitedToSomeProperties()
    {
        var world = await SeedAsync();
        var service = SupplierCatalogTestData.Row(world.SupplierOrgId, $"pulizia-{Guid.NewGuid():N}"[..20]);
        await SupplierCatalogTestData.SaveRowAsync(factory, service);
        var servicesUrl = $"/api/suppliers/{world.SupplierOrgId}/services?category=cleaning";
        var slotsUrl = $"/api/suppliers/{world.SupplierOrgId}/services/{service.Id}/slots";

        using (var owner = factory.CreateAuthenticatedClient(world.OwnerId, roles: "PropertyOwner"))
        {
            var services = await owner.GetAsync(servicesUrl);
            var text = await services.Content.ReadAsStringAsync();
            Assert.True(services.StatusCode == HttpStatusCode.OK, text);
            Assert.Contains(
                JsonSerializer.Deserialize<JsonElement>(text).GetProperty("items").EnumerateArray(),
                item => item.GetProperty("id").GetGuid() == service.Id);

            var slots = await owner.GetAsync(slotsUrl);
            Assert.True(slots.StatusCode == HttpStatusCode.OK, await slots.Content.ReadAsStringAsync());
        }

        using var collaborator = factory.CreateAuthenticatedClient(world.CollaboratorId);
        Assert.Equal(HttpStatusCode.Forbidden, (await collaborator.GetAsync(servicesUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await collaborator.GetAsync(slotsUrl)).StatusCode);
    }

    [PostgresFact]
    public async Task Create_WithoutProperty_TheRulesOfThePlaceAndOfTheBooking_AreProblemsTheClientReads()
    {
        var world = await SeedAsync();
        using var owner = factory.CreateAuthenticatedClient(world.OwnerId, roles: "PropertyOwner");

        await AssertProblemAsync(
            await owner.PostAsJsonAsync("/api/service-requests", Body(world, location: null)),
            ServiceRequestErrorCodes.LocationRequired);
        await AssertProblemAsync(
            await owner.PostAsJsonAsync("/api/service-requests", Body(world, bookingId: world.BookingId)),
            ServiceRequestErrorCodes.BookingRequiresProperty);

        var excursion = await owner.PostAsJsonAsync("/api/service-requests", Body(world, location: null, category: "excursions"));
        Assert.True(excursion.StatusCode == HttpStatusCode.Created, await excursion.Content.ReadAsStringAsync());
    }

    [PostgresFact]
    public async Task TheHostsOwnSupplier_IsOfferedAndChosenWithoutProperty_WithNoSurcharge_OnlyForWhoReachesTheWholeOrg()
    {
        var world = await SeedAsync();
        var ownSupplierOrgId = await SeedOwnSupplierAsync(world);
        const string picker = "/api/suppliers?accountScope=true&includeTrusted=true&category=cleaning";

        using (var owner = factory.CreateAuthenticatedClient(world.OwnerId, roles: "PropertyOwner"))
        {
            var offered = await owner.GetFromJsonAsync<JsonElement>(picker);
            var own = Assert.Single(offered.GetProperty("items").EnumerateArray(), s => s.GetProperty("orgId").GetGuid() == ownSupplierOrgId);
            Assert.True(own.GetProperty("hostOrigin").GetBoolean());

            var response = await owner.PostAsJsonAsync("/api/service-requests", Body(world with { SupplierOrgId = ownSupplierOrgId }));
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Created, text);
            var id = JsonSerializer.Deserialize<JsonElement>(text).GetProperty("id").GetGuid();
            Assert.Equal(0m, (await factory.LoadRequestAsync(id)).HostSurchargePercent);
        }

        using var collaborator = factory.CreateAuthenticatedClient(world.CollaboratorId);
        var limited = await collaborator.GetFromJsonAsync<JsonElement>(picker);
        Assert.DoesNotContain(limited.GetProperty("items").EnumerateArray(), s => s.GetProperty("orgId").GetGuid() == ownSupplierOrgId);
    }

    [PostgresFact]
    public async Task Create_WithoutProperty_WhileTheFlagIsOff_IsAValidationError()
    {
        using var off = new CasazenWebApplicationFactory();
        var ownerId = $"auth0|no-property-off-{Guid.NewGuid():N}";
        await off.SeedOrgForOwnerAsync(ownerId);
        using var owner = off.CreateAuthenticatedClient(ownerId, roles: "PropertyOwner");

        var response = await owner.PostAsJsonAsync("/api/service-requests", new
        {
            supplierOrgId = Guid.NewGuid(),
            category = "cleaning",
            location = MeetingPoint,
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync($"/api/suppliers/{Guid.NewGuid()}/services")).StatusCode);
    }

    private static object Body(World world, string? location = MeetingPoint, Guid? bookingId = null, string category = "cleaning") => new
    {
        supplierOrgId = world.SupplierOrgId,
        category,
        location,
        bookingId,
        scheduledStartUtc = ServiceRequestWorlds.Slot(),
        durationMinutes = 120,
    };

    private static async Task AssertProblemAsync(HttpResponseMessage response, string code)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.UnprocessableEntity, text);
        Assert.Equal(code, JsonSerializer.Deserialize<JsonElement>(text).GetProperty("code").GetString());
    }

    private sealed record World(
        string OwnerId, Guid OrgId, string CollaboratorId, Guid SupplierOrgId, string SupplierUserId, Guid BookingId, Guid GrantedPropertyId);

    private async Task ScheduleTodayAsync(Guid requestId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var request = await db.ServiceRequests.IgnoreQueryFilters().SingleAsync(r => r.Id == requestId);
        request.ScheduledStartUtc = DateTime.UtcNow;
        request.ScheduledEndUtc = DateTime.UtcNow.AddHours(2);
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedOwnSupplierAsync(World world)
    {
        var (_, supplierOrgId) = await SupplierCatalogTestData.SeedSupplierAsync(factory);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var profile = db.SupplierProfiles.Single(p => p.OrgId == supplierOrgId);
        profile.GuestPortalMarketplaceEnabled = false;
        profile.ComuniJson = """["Ostuni"]""";
        db.TrustedSuppliers.Add(new TrustedSupplier
        {
            OrgId = world.OrgId,
            SupplierOrgId = supplierOrgId,
            AssignedPropertyIds = [world.GrantedPropertyId],
            HostOrigin = true,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return supplierOrgId;
    }

    private async Task<World> SeedAsync()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var collaboratorId = await OrgTeamHttp.AddMemberAsync(factory, orgId, OrgRole.Collaborator, ["short-rent"]);
        var (supplierUserId, supplierOrgId) = await SupplierCatalogTestData.SeedSupplierAsync(factory);
        Guid bookingId;
        Guid memberId;
        Property granted;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (granted, _, _) = await HostScopeScenario.SeedPropertiesOfAsync(db, orgId, ownerId);
            memberId = await db.OrgMembers.IgnoreQueryFilters().Where(m => m.UserId == collaboratorId).Select(m => m.Id).SingleAsync();
            bookingId = await db.Bookings.IgnoreQueryFilters().Where(b => b.PropertyId == granted.Id).Select(b => b.Id).FirstAsync();
            db.SupplierProfiles.Single(p => p.OrgId == supplierOrgId).CategoriesJson = """["cleaning","excursions"]""";
            await db.SaveChangesAsync();
        }

        using var owner = factory.CreateAuthenticatedClient(ownerId, roles: "PropertyOwner");
        var limited = await owner.PutAsJsonAsync(
            $"/api/orgs/me/members/{memberId}/properties",
            new { propertyScope = "Selected", propertyIds = new[] { granted.Id } });
        Assert.Equal(HttpStatusCode.OK, limited.StatusCode);

        return new World(ownerId, orgId, collaboratorId, supplierOrgId, supplierUserId, bookingId, granted.Id);
    }
}
