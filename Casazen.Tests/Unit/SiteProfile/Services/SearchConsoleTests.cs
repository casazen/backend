using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Casazen.Core.Services;
using Casazen.Core.SiteProfile.Contracts;
using Casazen.Core.SiteProfile.Options;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.SiteProfile.Services.SearchConsole;
using Casazen.Web.Authorization;
using Casazen.Web.SiteProfile.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.SiteProfile.Services;

public class SearchConsoleTests
{
    private static readonly Uri Origin = new("https://www.example.test/");
    private const string Property = "sc-domain:example.test";

    [Theory]
    [InlineData(Property, true)]
    [InlineData("https://www.example.test/", true)]
    [InlineData("sc-domain:ample.test", false)]
    [InlineData("https://example.test/", false)]
    [InlineData("http://www.example.test/", false)]
    public void IsPropertyOf_ValidatesDomainBoundaries(string property, bool expected) =>
        Assert.Equal(expected, SearchInventory.IsPropertyOf(property, Origin));

    [Fact]
    public void Controller_RequiresStaffAndDisablesCaching()
    {
        var type = typeof(SearchConsoleController);
        Assert.Equal(CasazenPolicies.AdminOnly, type.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.True(type.GetCustomAttribute<Microsoft.AspNetCore.Mvc.ResponseCacheAttribute>()?.NoStore);
    }

    [Fact]
    public void Parse_RejectsOffsitePrivateAndQueryUrls()
    {
        var xml = Sitemap(["https://elsewhere.test/affitti-brevi", "https://www.example.test/app",
            "https://www.example.test/pms-ai?ref=user", "https://www.example.test/affitti-brevi"]);
        Assert.Equal("/affitti-brevi", Assert.Single(SearchInventory.Parse(xml, Origin, false)));
        Assert.Throws<System.Xml.XmlException>(() => SearchInventory.Parse("<!DOCTYPE x><x/>", Origin, false));
        Assert.Throws<InvalidDataException>(() => SearchInventory.Parse("<html/>", Origin, false));
    }

    [Theory]
    [InlineData("PASS", "Submitted and indexed", "indexed")]
    [InlineData("NEUTRAL", "URL is unknown to Google", "unknown")]
    [InlineData("NEUTRAL", "Page with redirect", "redirect")]
    [InlineData("NEUTRAL", "Crawled - currently not indexed", "crawled")]
    [InlineData("NEUTRAL", "Discovered - currently not indexed", "discovered")]
    [InlineData("FAIL", "Blocked by robots", "excluded")]
    [InlineData(null, null, "unavailable")]
    public void Classify_KeepsIndexStatesDistinct(string? verdict, string? reason, string expected) =>
        Assert.Equal(expected, SearchConsoleClient.Classify(verdict, reason));

    [Theory]
    [InlineData("Casa Zen PMS", "brand")]
    [InlineData("PMS case vacanze", "software")]
    [InlineData("imposta di soggiorno", "guides")]
    [InlineData("hotel a Como", "stays")]
    [InlineData("altro", "other")]
    public void Intent_GivesBrandPrecedence(string query, string expected) =>
        Assert.Equal(expected, SearchConsoleClient.Intent(query));

    [Fact]
    public void Inventory_DoesNotConfuseMissingSitemapAndMissingPage()
    {
        var pages = SearchInventory.Reconcile(new(null, []), null, ["/p/tassa-soggiorno/como"], []);
        Assert.Null(pages.Single(p => p.Path == "/").InSitemap);
        Assert.False(pages.Single(p => p.Group == "tax").Published);
        Assert.Equal("product", pages[SearchConsoleReport.InspectionQueue(pages, 1).Single()].Group);
    }

    [Fact]
    public async Task Sync_SavesEncryptedSnapshot_OnlyOnceAndPreservesItOnRevocation()
    {
        var handler = new GoogleFake();
        var clock = new Clock();
        var storage = new Mock<IFileStorage>();
        byte[]? saved = null;
        storage.Setup(x => x.PutAsync(StorageBucket.Private, It.IsAny<string>(), It.IsAny<Stream>(), "application/octet-stream", It.IsAny<CancellationToken>()))
            .Callback<StorageBucket, string, Stream, string, CancellationToken>((_, _, stream, _, _) =>
                saved = ((MemoryStream)stream).ToArray()).Returns(Task.CompletedTask);
        storage.Setup(x => x.OpenReadAsync(StorageBucket.Private, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => saved == null ? null : new MemoryStream(saved));
        var settings = Microsoft.Extensions.Options.Options.Create(new SearchConsoleOptions { Property = Property, ClientEmail = "test@example.com", DailyInspections = 1 });
        var auth = new Mock<ISearchConsoleAccess>();
        auth.Setup(a => a.GetTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("test-only");
        var content = new Mock<ISeoContentService>();
        content.Setup(x => x.GetPublishedPagesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new SeoPublishedPagesDto(null, []));
        var service = new SearchConsoleReport(settings, new PublicSiteLinks(Microsoft.Extensions.Options.Options.Create(new PublicSiteOptions
        {
            PublicSiteBaseUrl = Origin.AbsoluteUri,
        })), content.Object, new SearchConsoleClient(new HttpClient(handler), auth.Object, settings), storage.Object,
            new EphemeralDataProtectionProvider(), NullLogger<SearchConsoleReport>.Instance, clock);
        await service.SynchronizeAsync(default);
        Assert.Equal("disconnected", (await service.ReadAsync(default)).State);
        Assert.Null(saved);
        settings.Value.PrivateKey = "fixture";
        Assert.Equal("pending", (await service.ReadAsync(default)).State);
        await service.SynchronizeAsync(default);
        await service.SynchronizeAsync(default);
        var report = await service.ReadAsync(default);
        Assert.Equal("ready", report.State);
        Assert.Equal(1, handler.Inspections);
        Assert.Equal(6, handler.ItalyCalls);
        Assert.Equal(4, report.Windows.Count);
        Assert.Equal(28, report.Windows[0].End.DayNumber - report.Windows[1].End.DayNumber);
        Assert.Equal(27, report.Windows[0].End.DayNumber - report.Windows[0].Start.DayNumber);
        Assert.Equal(100, report.Windows[0].Total?.Impressions);
        Assert.Equal(50, report.Windows[0].ByIntent["software"].Impressions);
        Assert.Equal(0, report.Windows[0].ByPath["/"].Clicks);
        Assert.DoesNotContain("example.test", Encoding.UTF8.GetString(saved!));
        Assert.DoesNotContain("test-only", JsonSerializer.Serialize(report));
        Assert.DoesNotContain("secret-query", JsonSerializer.Serialize(report));
        clock.Today = clock.Today.AddDays(1);
        handler.Error = HttpStatusCode.Forbidden;
        await service.SynchronizeAsync(default);
        var stale = await service.ReadAsync(default);
        Assert.Equal("permission", stale.State);
        Assert.Equal(report.UpdatedAt, stale.UpdatedAt);
        Assert.Equal(report.Pages, stale.Pages);
        clock.Today = clock.Today.AddDays(1);
        handler.Error = HttpStatusCode.TooManyRequests;
        await service.SynchronizeAsync(default);
        Assert.Equal("quota", (await service.ReadAsync(default)).State);
        Assert.Equal(1, handler.Inspections);
    }

    private static string Sitemap(string[] urls) => "<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">"
        + string.Concat(urls.Select(u => $"<url><loc>{u}</loc></url>")) + "</urlset>";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Today { get; set; } = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Today;
    }

    private sealed class GoogleFake : HttpMessageHandler
    {
        public int Inspections { get; private set; }
        public int ItalyCalls { get; private set; }
        public HttpStatusCode? Error { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.Null(request.Headers.Authorization);
                return new(HttpStatusCode.OK) { Content = new StringContent(Sitemap([Origin.AbsoluteUri])) };
            }
            Assert.Equal("test-only", request.Headers.Authorization?.Parameter);
            if (Error is { } error)
            {
                var response = new HttpResponseMessage(error);
                response.Headers.RetryAfter = new(TimeSpan.FromMinutes(2));
                return response;
            }
            if (request.RequestUri!.Host == "searchconsole.googleapis.com")
            {
                Inspections++;
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { inspectionResult = new { indexStatusResult = new { verdict = "PASS" } } }),
                };
            }
            var json = await request.Content!.ReadAsStringAsync(ct);
            if (json.Contains("ita")) ItalyCalls++;
            var query = json.Contains("\"query\"");
            var page = json.Contains("\"page\"");
            var key = query ? "PMS secret-query" : Origin.AbsoluteUri;
            var row = new { keys = new[] { key }, clicks = 0.0m, impressions = query || page ? 50.0m : 100.0m };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { rows = new[] { row } }) };
        }
    }
}
