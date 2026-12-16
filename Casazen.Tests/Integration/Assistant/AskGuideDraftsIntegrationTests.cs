using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class AskActionsEnabledFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Features:GuestPortal"] = "true",
                ["Features:MessageAssistant"] = "true",
                ["Features:AskActions"] = "true",
            }));
    }
}

public class AskGuideDraftsIntegrationTests(AskActionsEnabledFactory factory) : IClassFixture<AskActionsEnabledFactory>
{
    private const string Path = "/api/ask/guide-drafts";

    [PostgresFact]
    public async Task Draft_OwnProperty_ReturnsASectionToApproveWithoutSavingIt()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var propertyId = await AddPropertyAsync(orgId, ownerId);
        using var owner = factory.CreateAuthenticatedClient(ownerId, roles: "PropertyOwner");

        var response = await owner.PostAsJsonAsync(Path, new { propertyId, section = "arrival" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var draft = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("arrival", draft.GetProperty("section").GetString());
        Assert.Equal("property", draft.GetProperty("source").GetString());
        Assert.Contains("dalle 16:00", draft.GetProperty("text").GetString());
        Assert.Null(await GuideOfAsync(propertyId));
    }

    [PostgresFact]
    public async Task Draft_PropertyOfAnotherOrg_Returns404()
    {
        var (ownerId, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var (otherOwnerId, otherOrgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var otherProperty = await AddPropertyAsync(otherOrgId, otherOwnerId);
        using var owner = factory.CreateAuthenticatedClient(ownerId, roles: "PropertyOwner");

        var response = await owner.PostAsJsonAsync(Path, new { propertyId = otherProperty, section = "arrival" });

        await OrgTeamHttp.AssertProblemAsync(response, HttpStatusCode.NotFound, "not_found");
    }

    [PostgresFact]
    public async Task Draft_SectionWithSecrets_Returns400()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var propertyId = await AddPropertyAsync(orgId, ownerId);
        using var owner = factory.CreateAuthenticatedClient(ownerId, roles: "PropertyOwner");

        var response = await owner.PostAsJsonAsync(Path, new { propertyId, section = "access" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [PostgresFact]
    public async Task Navigation_WithTopicsAndNoProvider_AnswersUnknown()
    {
        var (ownerId, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var owner = factory.CreateAuthenticatedClient(ownerId, roles: "PropertyOwner");

        var response = await owner.PostAsJsonAsync("/api/ask/navigation", new
        {
            text = "come preparo le istruzioni per gli ospiti?",
            topics = new[] { new { id = "arrival-instructions", hint = "Arrival instructions for the guests" } },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("unknown", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("kind").GetString());

        var tooLong = await owner.PostAsJsonAsync("/api/ask/navigation", new { text = new string('a', 201) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
    }

    [Fact]
    public async Task Draft_FlagOff_Returns404BeforeAuthentication()
    {
        await using var off = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:AskActions"] = "false" })));
        using var anonymous = off.CreateClient();

        var response = await anonymous.PostAsJsonAsync(Path, new { propertyId = Guid.NewGuid(), section = "arrival" });

        await OtaPartnerApiFeatureFlagTests.AssertNotFoundProblemAsync(response);
    }

    private async Task<Guid> AddPropertyAsync(Guid orgId, string ownerId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var property = HostScopeScenario.NewProperty(orgId, ownerId, "Casa delle istruzioni");
        property.CheckInFrom = new TimeOnly(16, 0);
        db.Properties.Add(property);
        await db.SaveChangesAsync();
        return property.Id;
    }

    private async Task<string?> GuideOfAsync(Guid propertyId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return (await db.Properties.FindAsync(propertyId))?.GuestHouseGuideJson;
    }
}

public class AskPropertyAndExtrasDraftsIntegrationTests(AskActionsEnabledFactory factory) : IClassFixture<AskActionsEnabledFactory>
{
    [PostgresFact]
    public async Task PropertyDraft_HouseRules_ReturnsTheRulesToApproveWithoutSavingThem()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var propertyId = await AddPropertyAsync(orgId, ownerId);
        using var owner = factory.CreateAuthenticatedClient(ownerId, roles: "PropertyOwner");

        var response = await owner.PostAsJsonAsync("/api/ask/property-drafts", new { propertyId, kind = "houseRules" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var draft = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("houseRules", draft.GetProperty("kind").GetString());
        Assert.Contains("Non è consentito fumare", draft.GetProperty("fields").GetProperty("houseRules").GetString());
        Assert.Equal(string.Empty, (await PropertyOfAsync(propertyId)).HouseRules);
    }

    [PostgresFact]
    public async Task PropertyDraft_Listing_ReturnsATitleThatFitsTheListing()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var propertyId = await AddPropertyAsync(orgId, ownerId);
        using var owner = factory.CreateAuthenticatedClient(ownerId, roles: "PropertyOwner");

        var response = await owner.PostAsJsonAsync("/api/ask/property-drafts", new { propertyId, kind = "listing", request = "tono caldo" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var fields = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fields");
        Assert.InRange(fields.GetProperty("listingTitle").GetString()!.Length, 1, 60);
        Assert.False(string.IsNullOrWhiteSpace(fields.GetProperty("description").GetString()));
    }

    [PostgresFact]
    public async Task PropertyDraft_UnknownKindOrAnotherOrg_IsRefused()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var propertyId = await AddPropertyAsync(orgId, ownerId);
        var (otherOwnerId, otherOrgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var otherProperty = await AddPropertyAsync(otherOrgId, otherOwnerId);
        using var owner = factory.CreateAuthenticatedClient(ownerId, roles: "PropertyOwner");

        var unknown = await owner.PostAsJsonAsync("/api/ask/property-drafts", new { propertyId, kind = "cin" });
        var other = await owner.PostAsJsonAsync("/api/ask/property-drafts", new { propertyId = otherProperty, kind = "houseRules" });
        var otherExtras = await owner.PostAsJsonAsync("/api/ask/extras-drafts", new { propertyId = otherProperty });

        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        await OrgTeamHttp.AssertProblemAsync(other, HttpStatusCode.NotFound, "not_found");
        await OrgTeamHttp.AssertProblemAsync(otherExtras, HttpStatusCode.NotFound, "not_found");
    }

    [PostgresFact]
    public async Task ExtrasDraft_OwnProperty_ProposesExtrasWithoutSavingThem()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var propertyId = await AddPropertyAsync(orgId, ownerId);
        using var owner = factory.CreateAuthenticatedClient(ownerId, roles: "PropertyOwner");

        var response = await owner.PostAsJsonAsync("/api/ask/extras-drafts", new { propertyId });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var extras = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("extras");
        Assert.InRange(extras.GetArrayLength(), 1, 3);
        Assert.Equal("Check-in anticipato", extras[0].GetProperty("name").GetString());
        Assert.Equal("EarlyCheckIn", extras[0].GetProperty("calendar").GetString());
        using var scope = factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AppDbContext>().GuestHostExtras.AnyAsync(x => x.OrgId == orgId));
    }

    [Fact]
    public async Task Drafts_FlagOff_Return404BeforeAuthentication()
    {
        await using var off = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:AskActions"] = "false" })));
        using var anonymous = off.CreateClient();

        await OtaPartnerApiFeatureFlagTests.AssertNotFoundProblemAsync(
            await anonymous.PostAsJsonAsync("/api/ask/property-drafts", new { propertyId = Guid.NewGuid(), kind = "listing" }));
        await OtaPartnerApiFeatureFlagTests.AssertNotFoundProblemAsync(
            await anonymous.PostAsJsonAsync("/api/ask/extras-drafts", new { propertyId = Guid.NewGuid() }));
    }

    private async Task<Guid> AddPropertyAsync(Guid orgId, string ownerId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var property = HostScopeScenario.NewProperty(orgId, ownerId, "Casa delle bozze");
        property.SmokingPolicy = SmokingPolicy.No;
        db.Properties.Add(property);
        await db.SaveChangesAsync();
        return property.Id;
    }

    private async Task<Property> PropertyOfAsync(Guid propertyId)
    {
        using var scope = factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<AppDbContext>().Properties.FindAsync(propertyId))!;
    }
}
