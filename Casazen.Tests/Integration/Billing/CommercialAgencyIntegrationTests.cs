using System.Net;
using System.Net.Http.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class CommercialAgencyIntegrationTests(CasazenWebApplicationFactory factory) : IClassFixture<CasazenWebApplicationFactory>
{
    [Fact]
    public async Task NewHost_WithoutCommercialSelection_StillRequiresPayment()
    {
        var userId = $"auth0|no-commercial-{Guid.NewGuid():N}";
        using var client = factory.CreateAuthenticatedClient(userId, roles: string.Empty);
        var response = await client.PostAsJsonAsync("/api/users/onboarding", new
        {
            rentalType = "ShortTerm",
            consents = new
            {
                tosAccepted = true,
                tosVersion = "2026-06-v1",
                privacyAccepted = true,
                privacyVersion = "2026-06-v1",
                dpaAccepted = true,
                dpaVersion = "2026-06-v1",
                subprocessorsAcknowledged = true,
                subprocessorsVersion = "2026-06-v1",
            },
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var profile = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/users/me");
        Assert.True(profile.GetProperty("commercialSetupRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/properties")).StatusCode);
    }

    [Theory]
    [InlineData("ShortTerm")]
    [InlineData("LongTerm")]
    [InlineData("Both")]
    public async Task NewAgency_CreatesNamedOrganization_AndMakesFounderItsOwnerAdministrator(string area)
    {
        var userId = $"auth0|agency-founder-{Guid.NewGuid():N}";
        using var client = factory.CreateAuthenticatedClient(userId, roles: string.Empty);
        client.DefaultRequestHeaders.Add("X-Test-Previous-Offer", "true");
        var response = await client.PostAsJsonAsync("/api/users/onboarding", new
        {
            rentalType = area,
            commercialSignup = new { profile = "agency", rentalArea = area, agencyName = "Nuova Agenzia", planTier = "Agency", rooms = 3, addons = Array.Empty<string>() },
            consents = new
            {
                tosAccepted = true,
                tosVersion = "2026-06-v1",
                privacyAccepted = true,
                privacyVersion = "2026-06-v1",
                dpaAccepted = true,
                dpaVersion = "2026-06-v1",
                subprocessorsAcknowledged = true,
                subprocessorsVersion = "2026-06-v1",
            },
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = await db.Users.SingleAsync(u => u.Id == userId);
        var org = await db.Orgs.SingleAsync(o => o.Id == user.OrgId);
        Assert.Equal("Nuova Agenzia", org.Name);
        Assert.True(org.IsAgency);
        Assert.Equal(area, user.RentalType?.ToString());
        Assert.Equal(area, Casazen.Core.Services.CommercialSignup.Read(org.CommercialSignupJson)!.RentalArea);
        Assert.False(org.CommercialPaymentConfirmed);
        var founder = await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == userId);
        Assert.Equal(org.Id, founder.OrgId);
        Assert.Equal(OrgRole.Owner, founder.Role);
        Assert.Contains(await db.UserContextMemberships.IgnoreQueryFilters().Where(m => m.UserId == userId).Include(m => m.Role).ToListAsync(),
            m => m.ContextKey == "account" && m.Role.RoleKey == "org_owner");
        Assert.NotEqual(Casazen.Core.Entities.UserRole.Admin, user.Role);
    }
}
