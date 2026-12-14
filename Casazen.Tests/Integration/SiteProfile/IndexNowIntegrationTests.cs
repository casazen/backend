using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Integration;

// The endpoint has no feature flag: an empty IndexNow:ApiKey is what keeps it off (400 INDEXNOW_NOT_CONFIGURED).
public class IndexNowConfiguredFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["IndexNow:ApiKey"] = "it-indexnow-key",
            }));
    }
}

public class IndexNowIntegrationTests(IndexNowConfiguredFactory factory) : IClassFixture<IndexNowConfiguredFactory>
{
    private const string Path = "/api/indexnow/notify";

    [PostgresTheory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(10_001)]
    public async Task NotifyUrls_InvalidUrlList_Returns400ValidationProblem(int? urlCount)
    {
        object body = urlCount is int count
            ? new { urlList = Enumerable.Range(0, count).Select(i => $"https://casazen.it/p/{i}") }
            : new { };
        using var client = factory.CreateAuthenticatedClient($"auth0|indexnow-{Guid.NewGuid():N}", roles: "PropertyOwner");

        var response = await client.PostAsJsonAsync(Path, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(
            problem.GetProperty("errors").EnumerateObject(),
            error => error.Name.Equals("UrlList", StringComparison.OrdinalIgnoreCase));
    }

    [PostgresFact]
    public async Task NotifyUrls_ValidUrlList_Returns202WithQueuedCount()
    {
        using var client = factory.CreateAuthenticatedClient($"auth0|indexnow-{Guid.NewGuid():N}", roles: "PropertyOwner");

        var response = await client.PostAsJsonAsync(Path, new { urlList = new[] { "https://casazen.it/p/1", "https://casazen.it/p/2" } });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(2, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("queued").GetInt32());
    }

    [PostgresFact]
    public async Task NotifyUrls_ApiKeyNotConfigured_Returns400NotConfigured()
    {
        await using var unconfigured = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["IndexNow:ApiKey"] = "" })));
        using var client = unconfigured.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "test");
        client.DefaultRequestHeaders.Add("X-Test-User", $"auth0|indexnow-{Guid.NewGuid():N}");
        client.DefaultRequestHeaders.Add("X-Test-Roles", "PropertyOwner");

        var response = await client.PostAsJsonAsync(Path, new { urlList = new[] { "https://casazen.it/p/1" } });

        await OrgTeamHttp.AssertProblemAsync(response, HttpStatusCode.BadRequest, "INDEXNOW_NOT_CONFIGURED");
    }

    [Fact]
    public async Task NotifyUrls_WithoutAuth_Returns401BeforeValidation()
    {
        using var anonymous = factory.CreateClient();

        var response = await anonymous.PostAsJsonAsync(Path, new { urlList = Array.Empty<string>() });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
