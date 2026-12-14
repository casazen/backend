using System.Net;
using System.Net.Http.Json;
using Casazen.Core.Entities;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class PublicMarketingVisitPostgresTests(MarketingVisitPostgresTests.ProxiedFactory factory) : IClassFixture<MarketingVisitPostgresTests.ProxiedFactory>
{
    private const string Proxy = "10.0.0.5";
    private const string Browser = "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_0) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15";

    [PostgresFact]
    public async Task Beacon_TheSameClientTwice_CountsOnce_AnotherClientCounts()
    {
        var asset = await SeedAssetAsync(approved: true);
        using var client = factory.CreateClient();

        var first = await BeaconAsync(client, new { source = "casazen", campaign = asset }, "203.0.113.21");
        var second = await BeaconAsync(client, new { source = "casazen", campaign = asset }, "203.0.113.21");
        var other = await BeaconAsync(client, new { source = "casazen", campaign = asset }, "198.51.100.21");

        Assert.All(new[] { first, second, other }, r => Assert.Equal(HttpStatusCode.NoContent, r.StatusCode));
        Assert.Equal(2, await ClicksAsync(asset));
    }

    [PostgresFact]
    public async Task Beacon_TheRedirectAndTheLandingOfTheSameVisit_CountOnce()
    {
        var asset = await SeedAssetAsync(approved: true);
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var redirect = new HttpRequestMessage(HttpMethod.Get, $"/api/marketing/visit/{asset:D}");
        redirect.Headers.Add(TestPeerIpStartupFilter.HeaderName, Proxy);
        redirect.Headers.Add("X-Forwarded-For", "203.0.113.22");
        redirect.Headers.TryAddWithoutValidation("User-Agent", Browser);
        Assert.Equal(HttpStatusCode.Redirect, (await client.SendAsync(redirect)).StatusCode);
        await BeaconAsync(client, new { source = "casazen", campaign = asset }, "203.0.113.22");

        Assert.Equal(1, await ClicksAsync(asset));
    }

    [PostgresFact]
    public async Task Beacon_AnUnapprovedContent_OrAPreview_IsNotCounted_AndAnUnknownIdLooksTheSame()
    {
        var draft = await SeedAssetAsync(approved: false);
        var approved = await SeedAssetAsync(approved: true);
        using var client = factory.CreateClient();

        var unapproved = await BeaconAsync(client, new { source = "casazen", campaign = draft }, "203.0.113.23");
        var preview = await BeaconAsync(client, new { source = "casazen", campaign = approved }, "203.0.113.24",
            "facebookexternalhit/1.1 (+http://www.facebook.com/externalhit_uatext.php)");
        var unknown = await BeaconAsync(client, new { source = "casazen", campaign = Guid.NewGuid() }, "203.0.113.25");

        Assert.All(new[] { unapproved, preview, unknown }, r => Assert.Equal(HttpStatusCode.NoContent, r.StatusCode));
        Assert.Equal(0, await ClicksAsync(draft));
        Assert.Equal(0, await ClicksAsync(approved));
    }

    [PostgresFact]
    public async Task Beacon_AnotherSourceOrNoCampaign_IsRejected()
    {
        var asset = await SeedAssetAsync(approved: true);
        using var client = factory.CreateClient();

        var otherSource = await BeaconAsync(client, new { source = "newsletter", campaign = asset }, "203.0.113.26");
        var noCampaign = await BeaconAsync(client, new { source = "casazen" }, "203.0.113.27");
        var emptyCampaign = await BeaconAsync(client, new { source = "casazen", campaign = Guid.Empty }, "203.0.113.28");

        Assert.All(new[] { otherSource, noCampaign, emptyCampaign }, r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        Assert.Contains("marketing_visit_invalid", await otherSource.Content.ReadAsStringAsync());
        Assert.Equal(0, await ClicksAsync(asset));
    }

    private static Task<HttpResponseMessage> BeaconAsync(HttpClient client, object body, string visitor, string userAgent = Browser)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/public/marketing/visit") { Content = JsonContent.Create(body) };
        request.Headers.Add(TestPeerIpStartupFilter.HeaderName, Proxy);
        request.Headers.Add("X-Forwarded-For", visitor);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        return client.SendAsync(request);
    }

    private async Task<Guid> SeedAssetAsync(bool approved)
    {
        var property = await factory.SeedPropertyAsync($"auth0|beacon-{Guid.NewGuid():N}");
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var asset = new MarketingAsset
        {
            OrgId = property.OrgId,
            PropertyId = property.Id,
            Channel = "facebook",
            Subject = "Vendemmia",
            Body = "Vendemmia",
            Destination = "https://example.com/soggiorno",
            ApprovedAt = approved ? DateTime.UtcNow : null,
        };
        db.MarketingAssets.Add(asset);
        await db.SaveChangesAsync();
        return asset.Id;
    }

    private async Task<int> ClicksAsync(Guid asset)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.MarketingAssets.IgnoreQueryFilters().AsNoTracking().Where(a => a.Id == asset).Select(a => a.Clicks).SingleAsync();
    }
}
