using System.Net;
using Casazen.Core.Entities;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class MarketingVisitPostgresTests(MarketingVisitPostgresTests.ProxiedFactory factory) : IClassFixture<MarketingVisitPostgresTests.ProxiedFactory>
{
    private const string Proxy = "10.0.0.5";
    private const string Browser = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1";

    [PostgresFact]
    public async Task Visit_TheSameClientTwice_CountsOnce_AnotherClientCounts_AndEveryoneIsRedirected()
    {
        var asset = await SeedAssetAsync();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var first = await VisitAsync(client, asset, "203.0.113.7");
        var second = await VisitAsync(client, asset, "203.0.113.7");
        Assert.Equal(1, await ClicksAsync(asset));

        var other = await VisitAsync(client, asset, "198.51.100.7");
        Assert.Equal(2, await ClicksAsync(asset));

        foreach (var response in new[] { first, second, other })
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Contains($"utm_campaign={asset:D}", response.Headers.Location!.AbsoluteUri);
        }
    }

    [PostgresFact]
    public async Task Visit_ALinkPreviewOrAPrefetch_IsRedirectedButNotCounted()
    {
        var asset = await SeedAssetAsync();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var preview = await VisitAsync(client, asset, "203.0.113.8", "facebookexternalhit/1.1 (+http://www.facebook.com/externalhit_uatext.php)");
        var prefetch = await VisitAsync(client, asset, "203.0.113.9", Browser, ("Sec-Purpose", "prefetch"));

        Assert.Equal(HttpStatusCode.Redirect, preview.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, prefetch.StatusCode);
        Assert.Equal(0, await ClicksAsync(asset));
    }

    [PostgresFact]
    public async Task Visit_UnknownAsset_Is404()
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await VisitAsync(client, Guid.NewGuid(), "203.0.113.10");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static Task<HttpResponseMessage> VisitAsync(
        HttpClient client, Guid asset, string visitor, string userAgent = Browser, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/marketing/visit/{asset:D}");
        request.Headers.Add(TestPeerIpStartupFilter.HeaderName, Proxy);
        request.Headers.Add("X-Forwarded-For", visitor);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        foreach (var (name, value) in headers)
            request.Headers.Add(name, value);
        return client.SendAsync(request);
    }

    private async Task<Guid> SeedAssetAsync()
    {
        var property = await factory.SeedPropertyAsync($"auth0|visit-{Guid.NewGuid():N}");
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var asset = new MarketingAsset
        {
            OrgId = property.OrgId,
            PropertyId = property.Id,
            Channel = "instagram",
            Subject = "Weekend",
            Body = "Weekend",
            Destination = "https://example.com/soggiorno",
            ApprovedAt = DateTime.UtcNow,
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

    public sealed class ProxiedFactory : CasazenWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ForwardedHeaders:KnownNetworks"] = "10.0.0.0/8",
                ["ForwardedHeaders:ForwardLimit"] = "2",
            }));
            builder.ConfigureTestServices(services =>
                services.AddSingleton<IStartupFilter, TestPeerIpStartupFilter>());
        }
    }
}
