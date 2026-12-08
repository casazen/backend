using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Integration;

public class CrmMarketingFeatureFlagTests(CasazenWebApplicationFactory factory) : IClassFixture<CasazenWebApplicationFactory>
{
    /// <summary>
    /// While the flag is off nothing of the unfinished module is reachable, not even by an anonymous caller who would otherwise be asked for a
    /// token (404, never 401).
    /// </summary>
    [Theory]
    [InlineData("GET", "/api/campaigns")]
    [InlineData("GET", "/api/campaigns/segments")]
    [InlineData("POST", "/api/campaigns/segments")]
    [InlineData("POST", "/api/campaigns/segments/preview")]
    [InlineData("POST", "/api/campaigns")]
    [InlineData("GET", "/api/campaigns/00000000-0000-0000-0000-000000000001")]
    [InlineData("POST", "/api/campaigns/00000000-0000-0000-0000-000000000001/submit")]
    [InlineData("POST", "/api/campaigns/00000000-0000-0000-0000-000000000001/schedule")]
    [InlineData("GET", "/api/crm/guests")]
    [InlineData("POST", "/api/crm/guests/search")]
    [InlineData("POST", "/api/crm/contacts/00000000-0000-0000-0000-000000000001/send-confirmation")]
    [InlineData("GET", "/api/properties/00000000-0000-0000-0000-000000000001/welcome-link")]
    [InlineData("POST", "/api/properties/00000000-0000-0000-0000-000000000001/welcome-link")]
    [InlineData("POST", "/api/properties/00000000-0000-0000-0000-000000000001/welcome-link/rotate")]
    [InlineData("GET", "/api/crm/guests/00000000-0000-0000-0000-000000000001")]
    [InlineData("PUT", "/api/crm/guests/00000000-0000-0000-0000-000000000001/tags")]
    [InlineData("GET", "/api/crm/merge-candidates")]
    [InlineData("POST", "/api/crm/merge-candidates/00000000-0000-0000-0000-000000000001/dismiss")]
    [InlineData("POST", "/api/crm/merge-candidates/00000000-0000-0000-0000-000000000001/merge")]
    public async Task FeatureGate_CrmMarketingOff_CampaignsAnswer404_Test(string method, string path)
    {
        using var client = factory.CreateClient();

        var response = await client.SendAsync(OtaPartnerApiFeatureFlagTests.Request(method, path));

        await OtaPartnerApiFeatureFlagTests.AssertNotFoundProblemAsync(response);
    }

    [Fact]
    public async Task CrmMarketingEndpoints_FlagOn_AreReached_SoTheAuthenticationAsksForTheToken()
    {
        await using var enabled = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:CrmMarketing"] = "true" })));
        using var client = enabled.CreateClient();

        var campaigns = await client.SendAsync(OtaPartnerApiFeatureFlagTests.Request("GET", "/api/campaigns"));
        var crm = await client.SendAsync(OtaPartnerApiFeatureFlagTests.Request("GET", "/api/crm/guests"));
        var crmSearch = await client.SendAsync(OtaPartnerApiFeatureFlagTests.Request("POST", "/api/crm/guests/search"));

        Assert.Equal(HttpStatusCode.Unauthorized, campaigns.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, crm.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, crmSearch.StatusCode);
    }

    [Theory]
    [InlineData("/api/public/marketing/unsubscribe?orgId=00000000-0000-0000-0000-000000000001", "email_hash_missing")]
    [InlineData("/api/public/marketing/confirm?contactId=00000000-0000-0000-0000-000000000001", "expires_at_missing")]
    public async Task PublicMarketingEndpoints_AreNotBehindTheFlag_TheyAnswerTheirOwnProblems(string path, string code)
    {
        using var client = factory.CreateClient();

        var response = await client.SendAsync(OtaPartnerApiFeatureFlagTests.Request("POST", path));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task LegacyConfirmEmail_WithTheAddressInTheQuery_IsGone()
    {
        using var client = factory.CreateClient();

        var response = await client.SendAsync(OtaPartnerApiFeatureFlagTests.Request(
            "POST",
            "/api/public/marketing/confirm-email?guestId=00000000-0000-0000-0000-000000000001&email=mario%40example.com"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task PublicFeatures_Default_ReturnsCrmMarketingOff()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/public/features");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(body.RootElement.GetProperty("crmMarketing").GetBoolean());
    }

    [Fact]
    public async Task PublicFeatures_FlagOn_ReturnsCrmMarketingOn()
    {
        await using var enabled = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Features:CrmMarketing"] = "true" })));
        using var client = enabled.CreateClient();

        var response = await client.GetAsync("/api/public/features");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("crmMarketing").GetBoolean());
    }
}
