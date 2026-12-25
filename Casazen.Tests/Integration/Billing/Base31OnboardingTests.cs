using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class Base31OnboardingTests(Base31OnboardingTests.TestApp factory) : IClassFixture<Base31OnboardingTests.TestApp>
{
    public sealed class TestApp : CasazenWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Features:Base31Checkout"] = "true",
                ["Features:OctorateConnector"] = "true",
                ["Features:CheckInIdentityVerification"] = "true",
                ["Features:AiTokenCredit"] = "true",
                ["Features:MessageAssistant"] = "true",
                ["Features:ReportsSuite"] = "true",
                ["Billing:Base31:Prices:host"] = "price_base_host",
                ["Billing:Base31:Prices:extra-home"] = "price_extra_home",
                ["Billing:Base31:Prices:agency"] = "price_base_agency",
                ["Billing:Base31:Prices:ai"] = "price_base_ai",
                ["Billing:PreviousOfferSubjects:0"] = "auth0|contract-designated",
            }));
        }
    }

    private static object Registration(CommercialSignup selection) => new
    {
        rentalType = selection.RentalType,
        commercialSignup = selection,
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
    };

    [Theory]
    [InlineData(false, "ShortTerm")]
    [InlineData(false, "LongTerm")]
    [InlineData(true, "Both")]
    public async Task Onboarding_OnlyPaidBaseOpensIncludedModulesAndConfirmedExtras(bool agency, string area)
    {
        var user = $"auth0|new31-{Guid.NewGuid():N}";
        using var client = factory.CreateAuthenticatedClient(user);
        var choice = new CommercialSignup
        {
            Catalog = CommercialCatalogs.Base31,
            Profile = agency ? "agency" : "owner",
            PlanTier = agency ? "Agency" : "Starter",
            Rooms = 5,
            RentalArea = area,
            AgencyName = agency ? "Team Test" : null,
            Addons = ["ai"],
        };
        var first = await client.GetFromJsonAsync<JsonElement>("/api/users/me");
        Assert.False(first.GetProperty("previousOfferEligible").GetBoolean());
        Assert.Contains("ai", first.GetProperty("base31Purchasable").Deserialize<string[]>()!);
        Assert.DoesNotContain("sdi", first.GetProperty("base31Purchasable").Deserialize<string[]>()!);
        var sent = await client.PostAsJsonAsync("/api/users/onboarding", Registration(choice));
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        var before = await client.GetFromJsonAsync<JsonElement>("/api/users/me");
        Assert.True(before.GetProperty("commercialSetupRequired").GetBoolean());
        Assert.False(before.GetProperty("workspaceSubscriptionActive").GetBoolean());
        Assert.Empty(before.GetProperty("commercialEnabledAddons").EnumerateArray());
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var org = (await db.Orgs.FindAsync(before.GetProperty("orgId").GetGuid()))!;
        Assert.Equal(CommercialCatalogs.Base31, org.CommercialCatalog);
        Assert.Equal(choice.Fingerprint, CommercialSignup.Read(org.CommercialSignupJson)!.Fingerprint);
        Assert.Equal(agency, org.IsAgency);
        org.SubscriptionId = $"sub_{Guid.NewGuid():N}";
        org.SubscriptionStatus = SubscriptionStatus.Active;
        org.PlanTier = agency ? PlanTier.Agency : PlanTier.Starter;
        org.CommercialPaymentConfirmed = true;
        org.CommercialRoomAllowance = choice.Rooms;
        org.CommercialPaidAddonsJson = "[]";
        await db.SaveChangesAsync();
        var after = await client.GetFromJsonAsync<JsonElement>("/api/users/me");
        var modules = after.GetProperty("commercialEnabledAddons").Deserialize<string[]>()!;
        Assert.True(after.GetProperty("workspaceSubscriptionActive").GetBoolean());
        foreach (var included in new[] { "channels", "identification", "direct-booking", "compliance", "operations", "pricing" })
            Assert.Contains(included, modules);
        foreach (var blocked in new[] { "ai", "sdi", "crm", "revenue" })
            Assert.DoesNotContain(blocked, modules);
        org.CommercialPaidAddonsJson = """["ai","revenue"]""";
        await db.SaveChangesAsync();
        var paid = await client.GetFromJsonAsync<JsonElement>("/api/users/me");
        var enabled = paid.GetProperty("commercialEnabledAddons").Deserialize<string[]>()!;
        Assert.Contains("ai", enabled);
        Assert.Contains("pricing", enabled);
        Assert.DoesNotContain("revenue", enabled);
    }

    [Theory]
    [InlineData(PlanTier.Starter)]
    [InlineData(PlanTier.Agency)]
    public async Task BasePlan_UsesThePrices_WhileTheReportsStayClosedAndNothingIsForSale(PlanTier tier)
    {
        var user = $"auth0|prices31-{Guid.NewGuid():N}";
        using var client = factory.CreateAuthenticatedClient(user, "PropertyOwner");
        var property = await factory.SeedPropertyAsync(user, nightlyRate: 180m);
        async Task SetAsync(SubscriptionStatus status, string addons)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var org = (await db.Orgs.FindAsync(property.OrgId))!;
            org.CommercialCatalog = CommercialCatalogs.Base31;
            org.PlanTier = tier;
            org.SubscriptionId = $"sub_{org.Id:N}";
            org.StripeCustomerId = $"cus_{org.Id:N}";
            org.SubscriptionStatus = status;
            org.CommercialPaymentConfirmed = true;
            org.CommercialRoomAllowance = 5;
            org.CommercialPaidAddonsJson = addons;
            await db.SaveChangesAsync();
        }
        async Task AssertMissingAsync(string module, HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(("commercial_module_required", module), (error.GetProperty("code").GetString(), error.GetProperty("module").GetString()));
        }
        var config = $"/api/pricing-adapter/config/{property.Id}";
        var discounts = $"/api/properties/{property.Id}/stay-discounts";
        var withAi = $"/api/properties/{property.Id}/price-suggestion";
        await SetAsync(SubscriptionStatus.Active, "[]");

        var saved = await client.PostAsJsonAsync(config, new { isEnabled = true, adaptationFrequency = "daily", includeSeasonality = true, includePublicHolidays = true });

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(discounts)).StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(90, await db.SeasonalPriceSuggestions.IgnoreQueryFilters().CountAsync(row => row.PropertyId == property.Id));
        }
        foreach (var report in new[] { "/api/reports/performance", "/api/reports/suite/margins", "/api/reports/suite/revenue" })
            await AssertMissingAsync("revenue", await client.GetAsync(report));
        if (tier == PlanTier.Agency)
            await AssertMissingAsync("revenue", await client.GetAsync("/api/reports/by-owner"));

        await AssertMissingAsync("ai", await client.GetAsync(withAi));
        await SetAsync(SubscriptionStatus.Active, """["ai"]""");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(withAi)).StatusCode);

        foreach (var list in new[] { $"/api/billing/commercial-catalog?catalog={CommercialCatalogs.Base31}", "/api/billing/addons" })
            Assert.DoesNotContain((await client.GetFromJsonAsync<JsonElement[]>(list))!, item => item.GetProperty("code").GetString() == "pricing");
        var purchase = await client.PostAsJsonAsync("/api/billing/addons/pricing",
            new { planTier = tier.ToString(), unitPriceMonthly = 1m, quantity = 1, perUnitUsage = false });
        Assert.Equal("commercial_addon_unavailable", (await purchase.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        await SetAsync(SubscriptionStatus.Canceled, "[]");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(config)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(discounts)).StatusCode);
    }

    [Fact]
    public async Task Onboarding_InvitationBelongsToOneSubjectAndCheckoutCannotBypassIt()
    {
        var user = $"auth0|uninvited-{Guid.NewGuid():N}";
        using var client = factory.CreateAuthenticatedClient(user, "PropertyOwner");
        var old = Registration(new CommercialSignup { PlanTier = "Pro" });
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/users/onboarding", old)).StatusCode);
        await factory.SeedOrgForOwnerAsync(user, paidTier: null);
        var direct = await client.PostAsJsonAsync("/api/billing/checkout-session", new { planTier = "Pro", billingCountry = "IT" });
        Assert.Equal(HttpStatusCode.Forbidden, direct.StatusCode);
        using var invited = factory.CreateAuthenticatedClient("auth0|contract-designated");
        var profile = await invited.GetFromJsonAsync<JsonElement>("/api/users/me");
        Assert.True(profile.GetProperty("previousOfferEligible").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await invited.PostAsJsonAsync("/api/users/onboarding", old)).StatusCode);
    }

    [Fact]
    public async Task Checkout_RequiresAllActivePropertiesAndAcceptsARevisedQuoteBeforePayment()
    {
        var user = $"auth0|resume-{Guid.NewGuid():N}";
        using var client = factory.CreateAuthenticatedClient(user, "PropertyOwner");
        var first = await factory.SeedPropertyAsync(user, paidTier: null);
        await factory.SeedPropertyAsync(user, paidTier: null);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var org = (await db.Orgs.FindAsync(first.OrgId))!;
        var saved = new CommercialSignup { Catalog = 4, Rooms = 1, Addons = ["ai"] };
        org.CommercialCatalog = CommercialCatalogs.Base31;
        org.CommercialSignupJson = saved.Serialize();
        await db.SaveChangesAsync();

        Task<HttpResponseMessage> Checkout(CommercialSignup signup) =>
            client.PostAsJsonAsync("/api/billing/checkout-session", new
            {
                planTier = signup.PlanTier,
                commercialSignup = signup,
                billingCountry = "IT",
            });

        Assert.Equal(HttpStatusCode.Conflict, (await Checkout(saved)).StatusCode);
        var revised = saved with { Rooms = 2, Addons = [] };
        Assert.Equal(HttpStatusCode.Conflict, (await Checkout(revised with { RentalArea = "Both" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Checkout(revised)).StatusCode);
        await db.Entry(org).ReloadAsync();
        Assert.Equal(revised.Fingerprint, CommercialSignup.Read(org.CommercialSignupJson)?.Fingerprint);
        Assert.False(org.CommercialPaymentConfirmed);
    }

    [Fact]
    public async Task Onboarding_UnconfiguredExtraDoesNotProvisionAWorkspace()
    {
        using var client = factory.CreateAuthenticatedClient($"auth0|sdi-{Guid.NewGuid():N}");
        var request = Registration(new CommercialSignup { Catalog = 4, Addons = ["sdi"], VatCount = 1 });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync("/api/users/onboarding", request)).StatusCode);
        var me = await client.GetFromJsonAsync<JsonElement>("/api/users/me");
        Assert.False(me.TryGetProperty("orgId", out var id) && id.ValueKind == JsonValueKind.String);
    }
}
