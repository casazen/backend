using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class WorkspaceSubscriptionAccessTests(CasazenWebApplicationFactory factory) : IClassFixture<CasazenWebApplicationFactory>
{
    [Fact]
    public async Task PaymentAndOptionalModuleAffectOnlyTheSubscribedWorkspace()
    {
        var first = $"auth0|commercial-first-{Guid.NewGuid():N}";
        var second = $"auth0|commercial-second-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(first);
        var otherProperty = await factory.SeedPropertyAsync(second);
        using var client = factory.CreateAuthenticatedClient(first, roles: "PropertyOwner");
        using var other = factory.CreateAuthenticatedClient(second, roles: "PropertyOwner");

        async Task SetSubscription(Guid orgId, SubscriptionStatus status, string addons)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var org = await db.Orgs.FindAsync(orgId);
            Assert.NotNull(org);
            org.PlanTier = PlanTier.Pro;
            org.SubscriptionId = $"sub_{orgId:N}";
            org.CommercialPaymentConfirmed = true;
            org.SubscriptionStatus = status;
            org.CommercialPaidAddonsJson = addons;
            await db.SaveChangesAsync();
        }

        await SetSubscription(property.OrgId, SubscriptionStatus.None, "[]");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/properties")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/billing/subscription")).StatusCode);

        await SetSubscription(property.OrgId, SubscriptionStatus.Active, "[]");
        await SetSubscription(otherProperty.OrgId, SubscriptionStatus.Active, "[]");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/properties")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/orgs/me/branding")).StatusCode);
        var prices = $"/api/pricing-adapter/config/{property.Id}";
        const string report = "/api/reports/performance?from=2026-07-01&to=2026-07-31";
        async Task AssertMissing(string module, string path)
        {
            var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal(module, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("module").GetString());
        }
        await AssertMissing("pricing", prices);
        await AssertMissing("revenue", report);

        await SetSubscription(property.OrgId, SubscriptionStatus.Active, """["revenue"]""");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(prices)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(report)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync($"/api/pricing-adapter/config/{otherProperty.Id}")).StatusCode);
        var profile = await client.GetFromJsonAsync<JsonElement>("/api/users/me");
        Assert.True(profile.GetProperty("workspaceSubscriptionActive").GetBoolean());
        var enabled = profile.GetProperty("commercialEnabledAddons").Deserialize<string[]>()!;
        Assert.Contains("revenue", enabled);
        Assert.Contains("pricing", enabled);

        await SetSubscription(property.OrgId, SubscriptionStatus.Canceled, """["revenue"]""");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(prices)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/billing/subscription")).StatusCode);
    }

    [Fact]
    public async Task StarterCheckoutRemainsAvailableWhileSupplierWorkRequiresOperations()
    {
        var sub = $"auth0|commercial-operations-{Guid.NewGuid():N}";
        await factory.SeedOrgForOwnerAsync(sub, PlanTier.Starter);
        using var client = factory.CreateAuthenticatedClient(sub, roles: "PropertyOwner");
        var id = Guid.NewGuid();

        var compliance = await client.GetAsync("/api/compliance/summary");
        Assert.Equal(HttpStatusCode.Forbidden, compliance.StatusCode);
        Assert.Equal("compliance", (await compliance.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("module").GetString());

        async Task AssertOperationsRequired(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("commercial_module_required", error.GetProperty("code").GetString());
            Assert.Equal("operations", error.GetProperty("module").GetString());
        }

        // A supplier inbox query cannot exempt an unrelated host action or its host-only fallback.
        await AssertOperationsRequired(await client.GetAsync("/api/service-requests/counts?view=supplier"));
        await AssertOperationsRequired(await client.GetAsync($"/api/service-requests/{id}"));
        var checkout = $"/api/bookings/{id}/checkout-wizard/complete";
        await AssertOperationsRequired(await client.PostAsJsonAsync(checkout, new { confirmDeparture = true, supplierOrgId = id }));
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync(checkout, new { confirmDeparture = true, cleaningChoice = "Skip" })).StatusCode);
    }
}
