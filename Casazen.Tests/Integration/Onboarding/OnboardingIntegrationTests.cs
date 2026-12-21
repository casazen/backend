using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class OnboardingIntegrationTests : IClassFixture<CasazenWebApplicationFactory>
{
    private const string ConsentVersion = "2026-06-v1";
    private readonly CasazenWebApplicationFactory _factory;

    public OnboardingIntegrationTests(CasazenWebApplicationFactory factory) => _factory = factory;

    [Theory]
    [InlineData(OrgRole.Collaborator, true)]
    [InlineData(OrgRole.Collaborator, false)]
    [InlineData(OrgRole.Admin, true)]
    [InlineData(OrgRole.Owner, true)]
    public async Task RenewConsents_ExistingMember_PreservesRoleScopeAndPlan(OrgRole role, bool commercial)
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(_factory);
        var userId = role == OrgRole.Owner ? ownerId : await OrgTeamHttp.SeedMemberRowAsync(_factory, orgId, role);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var org = await db.Orgs.SingleAsync(o => o.Id == orgId);
        org.PlanTier = PlanTier.Agency;
        org.IsAgency = true;
        org.CommercialSignupJson = commercial
            ? new CommercialSignup { Profile = "agency", PlanTier = "Agency", AgencyName = org.Name }.Serialize()
            : null;
        var member = await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == userId);
        if (role == OrgRole.Collaborator)
            member.PropertyScope = PropertyScope.Selected;
        var user = await db.Users.SingleAsync(u => u.Id == userId);
        user.RentalType = role == OrgRole.Owner ? RentalType.ShortTerm : null;
        var records = db.ConsentRecords.IgnoreQueryFilters().Where(c => c.UserId == userId && c.OrgId == orgId);
        foreach (var record in await records.ToListAsync())
            record.Version = "old";
        await db.SaveChangesAsync();
        var original = (user.Role, user.RentalType, user.OrgId, member.Role, member.PropertyScope, org.PlanTier, org.CommercialSignupJson);
        var memberships = db.UserContextMemberships.Where(m => m.UserId == userId).OrderBy(m => m.Id).Select(m => m.RoleId);
        var roles = await memberships.ToArrayAsync();
        using var client = _factory.CreateAuthenticatedClient(userId, roles: string.Empty);
        var before = await client.GetFromJsonAsync<JsonElement>("/api/users/me");
        Assert.False(before.GetProperty("consentsAccepted").GetBoolean());
        var invalid = await client.PostAsJsonAsync("/api/users/onboarding/consents", new { tosAccepted = true, tosVersion = "old" });
        await OrgTeamHttp.AssertProblemAsync(invalid, HttpStatusCode.BadRequest, "stale_documents");
        Assert.Equal(4, await records.CountAsync());

        var response = await client.PostAsJsonAsync("/api/users/onboarding/consents", ValidConsents());
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var after = await client.GetFromJsonAsync<JsonElement>("/api/users/me");
        Assert.True(after.GetProperty("consentsAccepted").GetBoolean());
        Assert.False(after.GetProperty("onboardingRequired").GetBoolean());
        await db.Entry(member).ReloadAsync();
        await db.Entry(user).ReloadAsync();
        await db.Entry(org).ReloadAsync();
        Assert.Equal(original, (user.Role, user.RentalType, user.OrgId, member.Role, member.PropertyScope, org.PlanTier, org.CommercialSignupJson));
        Assert.Equal(roles, await memberships.ToArrayAsync());
        Assert.Equal(4, await records.CountAsync(c => c.Version == ConsentVersion));
    }

    [Fact]
    public async Task RenewConsents_NotOnboarded_DoesNotProvisionAnOrganization()
    {
        using var client = _factory.CreateAuthenticatedClient($"auth0|no-org-{Guid.NewGuid():N}", roles: string.Empty);
        var response = await client.PostAsJsonAsync("/api/users/onboarding/consents", ValidConsents());
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var profile = await client.GetFromJsonAsync<JsonElement>("/api/users/me");
        Assert.False(profile.TryGetProperty("orgId", out var orgId) && orgId.ValueKind == JsonValueKind.String);
    }

    [Fact]
    public async Task PostOnboarding_WithoutAuth_Returns401()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/users/onboarding", ValidOnboardingPayload("ShortTerm"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task PostOnboarding_InvalidRentalType_Returns400()
    {
        using var client = _factory.CreateAuthenticatedClient(roles: string.Empty);
        var response = await client.PostAsJsonAsync("/api/users/onboarding", ValidOnboardingPayload("Invalid"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>
    /// A1-35, A7-31: <c>Enum.TryParse</c> alone accepts a numeric string with no declared member ("7" is outside
    /// RentalType's 0-2 range) and would reach <c>MapRentalTypeToRoles</c> as a value nothing handles, throwing
    /// <c>ArgumentOutOfRangeException</c> -> 500 instead of a clean 400.
    /// </summary>
    [Fact]
    public async Task PostOnboarding_NumericRentalType_Returns400NotServerError()
    {
        using var client = _factory.CreateAuthenticatedClient(roles: string.Empty);
        var response = await client.PostAsJsonAsync("/api/users/onboarding", ValidOnboardingPayload("7"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("validation_error", problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task PostOnboarding_ShortTerm_ReturnsPropertyOwner()
    {
        await AssertOnboardingSuccess("ShortTerm", ["PropertyOwner"]);
    }

    [Fact]
    public async Task PostOnboarding_LongTerm_ReturnsLongTermLandlord()
    {
        await AssertOnboardingSuccess("LongTerm", ["LongTermLandlord"]);
    }

    [Fact]
    public async Task PostOnboarding_Both_ReturnsBothHostRoles()
    {
        await AssertOnboardingSuccess("Both", ["PropertyOwner", "LongTermLandlord"]);
    }

    private async Task AssertOnboardingSuccess(string rentalType, string[] expectedRoles)
    {
        var userId = $"auth0|onboarding-{Guid.NewGuid():N}";
        using var client = _factory.CreateAuthenticatedClient(userId, roles: string.Empty);

        var response = await client.PostAsJsonAsync("/api/users/onboarding", ValidOnboardingPayload(rentalType));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var assigned = body.GetProperty("rolesAssigned").EnumerateArray().Select(e => e.GetString()).ToArray();
        foreach (var role in expectedRoles)
            Assert.Contains(role, assigned);

        Assert.False(body.GetProperty("rolesSynced").GetBoolean());
        Assert.Equal("auth0_management_not_configured", body.GetProperty("rolesSyncError").GetString());

        var me = await client.GetAsync("/api/users/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        var profile = await me.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(rentalType, profile.GetProperty("rentalType").GetString());
    }

    [Fact]
    public async Task PutOnboarding_UpdatesRentalType_Idempotent()
    {
        var userId = $"auth0|onboarding-put-{Guid.NewGuid():N}";
        using var client = _factory.CreateAuthenticatedClient(userId, roles: string.Empty);

        var post = await client.PostAsJsonAsync("/api/users/onboarding", ValidOnboardingPayload("ShortTerm"));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);

        var put = await client.PutAsJsonAsync("/api/users/onboarding", new { rentalType = "LongTerm" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var body = await put.Content.ReadFromJsonAsync<JsonElement>();
        var assigned = body.GetProperty("rolesAssigned").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Single(assigned);
        Assert.Equal("LongTermLandlord", assigned[0]);
    }

    private static object ValidOnboardingPayload(string rentalType) => new
    {
        rentalType,
        consents = ValidConsents(),
    };

    private static object ValidConsents() => new
    {
        tosAccepted = true,
        tosVersion = ConsentVersion,
        privacyAccepted = true,
        privacyVersion = ConsentVersion,
        dpaAccepted = true,
        dpaVersion = ConsentVersion,
        subprocessorsAcknowledged = true,
        subprocessorsVersion = ConsentVersion,
    };
}
