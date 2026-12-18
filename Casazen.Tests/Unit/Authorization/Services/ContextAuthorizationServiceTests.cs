using Casazen.Core.Authorization;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Security.Claims;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class ContextAuthorizationServiceTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task CollaboratorMarketingFollowsTheOwnersGrant(bool grant, bool expected)
    {
        await using var db = OrgTeamTestData.NewDb();
        const string id = "auth0|marketing-collaborator";
        await SeedOnboardedUserAsync(db, id);
        var user = await db.Users.SingleAsync(u => u.Id == id);
        db.OrgMembers.Add(new Core.Entities.OrgMember
        {
            UserId = id,
            OrgId = user.OrgId!.Value,
            Role = Core.Entities.Enums.OrgRole.Collaborator,
            MarketingGranted = grant
        });
        db.UserContextMemberships.Add(new Core.Entities.UserContextMembership { UserId = id, ContextKey = "short-rent", RoleId = 9 });
        await db.SaveChangesAsync();
        var service = CreateService(db, BuildHttpContext(id, ["PropertyOwner"]));
        Assert.Equal(expected, await service.HasPermissionAsync(id, "short-rent", HostPermissions.Marketing));
        Assert.False(await service.HasPermissionAsync(id, "short-rent", HostPermissions.ApprovalDecide));
    }

    [Theory]
    [InlineData(Core.Entities.Enums.OrgRole.Admin, true)]
    [InlineData(Core.Entities.Enums.OrgRole.PropertyManager, false)]
    public async Task HasPermissionAsync_PropertyManagerProjection_GrantsMarketingToTheAdministratorOnly(
        Core.Entities.Enums.OrgRole role, bool expected)
    {
        await using var db = OrgTeamTestData.NewDb();
        var id = $"auth0|marketing-{role}";
        await SeedOnboardedUserAsync(db, id);
        var user = await db.Users.SingleAsync(u => u.Id == id);
        db.OrgMembers.Add(new Core.Entities.OrgMember { UserId = id, OrgId = user.OrgId!.Value, Role = role });
        db.UserContextMemberships.Add(new Core.Entities.UserContextMembership { UserId = id, ContextKey = "short-rent", RoleId = 7 });
        await db.SaveChangesAsync();
        var service = CreateService(db, BuildHttpContext(id, ["PropertyOwner"]));

        Assert.Equal(expected, await service.HasPermissionAsync(id, "short-rent", HostPermissions.Marketing));
        Assert.True(await service.HasPermissionAsync(id, "short-rent", "guest.read"));
    }

    [Fact]
    public async Task HasPermissionAsync_UserNotInDatabaseWithJwtPropertyOwner_DeniesHostContext()
    {
        await using var db = CreateDbContext();
        var httpContext = BuildHttpContext("auth0|jwt-only", ["PropertyOwner"]);
        var service = CreateService(db, httpContext);

        var allowed = await service.HasPermissionAsync("auth0|jwt-only", "short-rent", "property.read");

        Assert.False(allowed);
    }

    [Fact]
    public async Task HasPermissionAsync_OnboardedHostWithJwtPropertyOwner_GrantsShortRent()
    {
        await using var db = CreateDbContext();
        await SeedOnboardedUserAsync(db, "auth0|jwt-onboarded");
        var service = CreateService(db, BuildHttpContext("auth0|jwt-onboarded", ["PropertyOwner"]));

        Assert.True(await service.HasPermissionAsync("auth0|jwt-onboarded", "short-rent", "property.write"));
    }

    [Fact]
    public async Task HasPermissionAsync_DefaultPropertyOwnerRoleWithoutOnboarding_DeniesShortRentWrite()
    {
        await using var db = CreateDbContext();
        db.Users.Add(new Core.Entities.User
        {
            Id = "auth0|legacy-default",
            Email = "legacy@test.com",
            FirstName = "Legacy",
            LastName = "Default",
            Role = Core.Entities.UserRole.PropertyOwner,
            IsActive = true,
        });
        await db.SaveChangesAsync();
        var service = CreateService(db, BuildHttpContext("auth0|legacy-default", []));

        Assert.False(await service.HasPermissionAsync("auth0|legacy-default", "short-rent", "property.write"));
        Assert.False(await service.HasPermissionAsync("auth0|legacy-default", "short-rent", "guest.write"));
        Assert.False(await service.HasPermissionAsync("auth0|legacy-default", "short-rent", "booking.write"));
    }

    [Fact]
    public async Task HasPermissionAsync_OnboardedButConsentsOfOldVersion_DeniesHostContext()
    {
        await using var db = CreateDbContext();
        await SeedOnboardedUserAsync(db, "auth0|old-consents");
        var service = CreateService(
            db,
            BuildHttpContext("auth0|old-consents", ["PropertyOwner"]),
            new Dictionary<string, string?> { ["Legal:Documents:Dpa:Version"] = "2026-10-v2" });

        Assert.False(await service.HasPermissionAsync("auth0|old-consents", "short-rent", "property.read"));
    }

    [Fact]
    public async Task HasPermissionAsync_OnboardingCompletedWithoutConsents_DeniesHostContext()
    {
        await using var db = CreateDbContext();
        await SeedOnboardedUserAsync(db, "auth0|no-consents", withConsents: false);
        var service = CreateService(db, BuildHttpContext("auth0|no-consents", ["PropertyOwner"]));

        Assert.False(await service.HasPermissionAsync("auth0|no-consents", "short-rent", "property.read"));
    }

    [Fact]
    public async Task GetUserContextsAsync_AdminAndSupplierWithoutOnboarding_KeepTheirContexts()
    {
        await using var db = CreateDbContext();
        db.Users.Add(new Core.Entities.User
        {
            Id = "auth0|admin-supplier",
            Email = "admin@test.com",
            FirstName = "Admin",
            LastName = "User",
            Role = Core.Entities.UserRole.Admin,
            IsActive = true,
        });
        await db.SaveChangesAsync();
        var service = CreateService(db, BuildHttpContext("auth0|admin-supplier", ["Admin", "Supplier", "PropertyOwner"]));

        var contexts = await service.GetUserContextsAsync("auth0|admin-supplier");

        Assert.Contains(contexts, c => c.ContextKey == "admin");
        Assert.Contains(contexts, c => c.ContextKey == "supplier");
        Assert.DoesNotContain(contexts, c => c.ContextKey == "short-rent");
        Assert.True(await service.HasPermissionAsync("auth0|admin-supplier", "admin", "admin.users.manage"));
    }

    [Fact]
    public async Task GetUserContextsAsync_NewUserWithRoleNone_HasNoContext()
    {
        await using var db = CreateDbContext();
        db.Users.Add(new Core.Entities.User
        {
            Id = "auth0|new-user",
            Email = "new@test.com",
            FirstName = "New",
            LastName = "User",
            IsActive = true,
        });
        await db.SaveChangesAsync();
        var service = CreateService(db, BuildHttpContext("auth0|new-user", []));

        Assert.Empty(await service.GetUserContextsAsync("auth0|new-user"));
    }

    [Fact]
    public async Task HasPermissionAsync_WhenUserInactive_ReturnsFalse()
    {
        await using var db = CreateDbContext();
        db.Users.Add(new Core.Entities.User
        {
            Id = "auth0|inactive",
            Email = "inactive@test.com",
            FirstName = "Inactive",
            LastName = "User",
            IsActive = false,
        });
        await db.SaveChangesAsync();

        var httpContext = BuildHttpContext("auth0|inactive", ["PropertyOwner"]);
        var service = CreateService(db, httpContext);

        var allowed = await service.HasPermissionAsync("auth0|inactive", "short-rent", "property.read");

        Assert.False(allowed);
    }

    [Fact]
    public async Task HasPermissionOrThrowAsync_AnErrorReadingTheMemberships_IsThrown_WhileHasPermissionAsyncAnswersNo()
    {
        await using var db = CreateDbContext();
        await SeedOnboardedUserAsync(db, "auth0|passing-error");
        var service = CreateService(db, BuildHttpContext("auth0|passing-error", []));
        Assert.True(await service.HasPermissionOrThrowAsync("auth0|passing-error", "short-rent", "booking.read"));

        await db.DisposeAsync();
        var otherService = CreateService(db, BuildHttpContext("auth0|passing-error", []));

        Assert.False(await otherService.HasPermissionAsync("auth0|passing-error", "short-rent", "booking.read"));
        await Assert.ThrowsAnyAsync<Exception>(() => otherService.HasPermissionOrThrowAsync("auth0|passing-error", "short-rent", "booking.read"));
    }

    [Fact]
    public async Task GetUserContextsAsync_MergesJwtSupplier_WhenDbHasHostMembership()
    {
        await using var db = CreateDbContext();
        await SeedOnboardedUserAsync(db, "auth0|dual");
        db.UserContextMemberships.Add(new Core.Entities.UserContextMembership
        {
            UserId = "auth0|dual",
            ContextKey = "short-rent",
            RoleId = 1,
        });
        await db.SaveChangesAsync();

        var httpContext = BuildHttpContext("auth0|dual", ["PropertyOwner", "Supplier"]);
        var service = CreateService(db, httpContext);

        var contexts = await service.GetUserContextsAsync("auth0|dual");

        Assert.Contains(contexts, c => c.ContextKey == "short-rent");
        Assert.Contains(contexts, c => c.ContextKey == "supplier");
    }

    [Fact]
    public async Task GetUserContextsAsync_WhenNoMembershipAndNoJwt_FallsBackToUserRoleEnum()
    {
        await using var db = CreateDbContext();
        await SeedOnboardedUserAsync(db, "auth0|db-role");

        var httpContext = BuildHttpContext("auth0|db-role", []);
        var service = CreateService(db, httpContext);

        var contexts = await service.GetUserContextsAsync("auth0|db-role");

        Assert.Contains(contexts, c => c.ContextKey == "short-rent");
    }

    [Fact]
    public void BuildFallbackAccess_PropertyOwner_HasShortRentPermissions()
    {
        var contexts = ContextAccessBootstrap.BuildFallbackAccess(["PropertyOwner"]);

        Assert.Contains(contexts, c => c.ContextKey == "short-rent");
        var shortRent = contexts.Single(c => c.ContextKey == "short-rent");
        Assert.Contains(shortRent.Permissions, p => p == "property.read");
        Assert.Contains(shortRent.Permissions, p => p == "booking.read");
    }

    [Fact]
    public void BuildFallbackAccess_LongTermLandlord_HasLongRentPropertyPermissions()
    {
        var contexts = ContextAccessBootstrap.BuildFallbackAccess(["LongTermLandlord"]);

        var longRent = Assert.Single(contexts, c => c.ContextKey == "long-rent");
        Assert.Contains(longRent.Permissions, p => p == "property.read");
        Assert.Contains(longRent.Permissions, p => p == "property.write");
        Assert.DoesNotContain(longRent.Permissions, p => p == "booking.read");
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task LongRent_WithTheInternalFlag_StaysOnlyForTheOrgsTheStaffMarked(bool flagOn, bool internalOrg, bool expected)
    {
        await using var db = CreateDbContext();
        var id = $"auth0|long-internal-{flagOn}-{internalOrg}";
        await SeedOnboardedUserAsync(db, id, Core.Entities.UserRole.LongTermLandlord);
        var org = await db.Orgs.SingleAsync(o => o.Id == db.Users.Single(u => u.Id == id).OrgId);
        org.LongRentInternal = internalOrg;
        await db.SaveChangesAsync();
        var flags = new TestFeatureFlags(flagOn ? [Casazen.Core.Features.FeatureFlags.LongRentInternal] : []);
        var service = CreateService(db, BuildHttpContext(id, ["LongTermLandlord"]), flags: flags);

        Assert.Equal(expected, await service.HasPermissionAsync(id, "long-rent", "property.read"));
        Assert.Equal(expected, (await service.GetUserContextsAsync(id)).Any(c => c.ContextKey == "long-rent"));
    }

    [Fact]
    public async Task HasPermissionAsync_LongTermLandlord_HasPropertyPermissionsOnlyInLongRent()
    {
        await using var db = CreateDbContext();
        await SeedOnboardedUserAsync(db, "auth0|long-only", Core.Entities.UserRole.LongTermLandlord);
        var httpContext = BuildHttpContext("auth0|long-only", ["LongTermLandlord"]);
        var service = CreateService(db, httpContext);

        Assert.True(await service.HasPermissionAsync("auth0|long-only", "long-rent", "property.read"));
        Assert.True(await service.HasPermissionAsync("auth0|long-only", "long-rent", "property.write"));
        Assert.False(await service.HasPermissionAsync("auth0|long-only", "short-rent", "property.read"));
        Assert.False(await service.HasPermissionAsync("auth0|long-only", "short-rent", "property.write"));
        Assert.False(await service.HasPermissionAsync("auth0|long-only", "short-rent", "booking.read"));
    }

    [Fact]
    public async Task HasPermissionAsync_LongRentMembership_WithStaleJwtRole_DoesNotGrantShortRentPropertyPermissions()
    {
        await using var db = CreateDbContext();
        if (!await db.AppContexts.AnyAsync(c => c.Key == "long-rent"))
        {
            db.AppContexts.Add(new Core.Entities.AppContext { Key = "long-rent", DisplayName = "Affitti lungo termine" });
        }

        db.Roles.Add(new Core.Entities.Role
        {
            Id = 20,
            ContextKey = "long-rent",
            RoleKey = "long_term_landlord",
            Permissions =
            [
                new Core.Entities.RolePermission { RoleId = 20, PermissionKey = "property.read" },
                new Core.Entities.RolePermission { RoleId = 20, PermissionKey = "property.write" },
                new Core.Entities.RolePermission { RoleId = 20, PermissionKey = "lease.read" },
            ],
        });
        await SeedOnboardedUserAsync(db, "auth0|long-membership", Core.Entities.UserRole.LongTermLandlord);
        var orgId = await db.Users.Where(u => u.Id == "auth0|long-membership").Select(u => u.OrgId).SingleAsync();
        db.OrgMembers.Add(new Core.Entities.OrgMember
        {
            UserId = "auth0|long-membership",
            OrgId = orgId!.Value,
            Role = Core.Entities.Enums.OrgRole.Owner,
            Status = Core.Entities.Enums.OrgMemberStatus.Active,
        });
        db.UserContextMemberships.Add(new Core.Entities.UserContextMembership
        {
            UserId = "auth0|long-membership",
            ContextKey = "long-rent",
            RoleId = 20,
        });
        await db.SaveChangesAsync();

        var httpContext = BuildHttpContext("auth0|long-membership", ["PropertyOwner"]);
        var service = CreateService(db, httpContext);

        Assert.True(await service.HasPermissionAsync("auth0|long-membership", "long-rent", "property.write"));
        Assert.False(await service.HasPermissionAsync("auth0|long-membership", "short-rent", "property.write"));
        Assert.False(await service.HasPermissionAsync("auth0|long-membership", "short-rent", "booking.read"));
    }

    private static AppDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static ContextAuthorizationService CreateService(
        AppDbContext db,
        HttpContext httpContext,
        IDictionary<string, string?>? settings = null,
        Casazen.Core.Features.IFeatureFlags? flags = null)
    {
        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? new Dictionary<string, string?>()).Build();
        var store = new UserAuthorizationSnapshotStore(
            db,
            new MemoryCache(new MemoryCacheOptions()),
            accessor,
            configuration);
        return new ContextAuthorizationService(
            store,
            new LegalDocumentService(configuration, NullLogger<LegalDocumentService>.Instance),
            accessor,
            NullLogger<ContextAuthorizationService>.Instance,
            flags);
    }

    /// <summary>
    /// A host who completed the onboarding (PL-02): org, <c>OnboardingCompletedAt</c> and, unless told otherwise, the
    /// consents of the current (default) document versions.
    /// </summary>
    private static async Task SeedOnboardedUserAsync(
        AppDbContext db,
        string userId,
        Core.Entities.UserRole role = Core.Entities.UserRole.PropertyOwner,
        bool withConsents = true)
    {
        var org = new Core.Entities.Org { Name = $"Org {userId}", Slug = $"org-{Guid.NewGuid():N}" };
        db.Orgs.Add(org);
        var user = new Core.Entities.User
        {
            Id = userId,
            Email = $"{Guid.NewGuid():N}@test.com",
            FirstName = "Host",
            LastName = "User",
            Role = role,
            OrgId = org.Id,
            IsActive = true,
        };
        db.Users.Add(user);
        if (withConsents)
            await HostOnboardingSeed.MarkOnboardedAsync(db, user, org.Id, new LegalDocumentService(new ConfigurationBuilder().Build(), NullLogger<LegalDocumentService>.Instance));
        else
            user.OnboardingCompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    private static HttpContext BuildHttpContext(string userId, string[] roles)
    {
        var claims = new List<Claim> { new("sub", userId) };
        claims.AddRange(roles.Select(r => new Claim("https://casazen.app/roles", r)));
        // OnTokenValidated maps Auth0 roles to the standard claims used by AdminOnly.
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));

        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")),
        };
        return context;
    }
}
