using System.Net;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Services;
using Casazen.Infrastructure.SiteProfile.Services.SearchConsole;
using Casazen.Web.Seo;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.SiteProfile.Services;

public class SeoGrowthTests
{
    [Fact]
    public void Sitemap_ReconcilesAndDeduplicates()
    {
        Assert.Empty(SitemapInventory.Build(0, 0, []).Entries);
        var result = SitemapInventory.Build(4, 1, [("/a", DateTime.UnixEpoch), ("/a", DateTime.UnixEpoch.AddDays(1))]);
        Assert.Equal(new SitemapCounts(4, 1, 1, 1, 0, 1), result.Counts);
        Assert.Equal(DateTime.UnixEpoch.AddDays(1), Assert.Single(result.Entries).LastModified);
    }

    [Fact]
    public void AnnualReview_DoesNotExpireCitationsOrChangeApprovedCopy()
    {
        Assert.Null(SeoReviewSchedule.Deadline("Delibera comunale 2024"));
        var end = SeoReviewSchedule.Deadline("<p>Tariffe 2026</p>");
        Assert.Equal(new DateOnly(2026, 12, 31), end);
        Assert.Equal(end, SeoReviewSchedule.Deadline("Valido fino al 31/12/2026"));
        Assert.Equal("expired", SeoReviewSchedule.Reason(new(2027, 1, 1), end, false, [], null));
        Assert.Equal("due", SeoReviewSchedule.Reason(new(2026, 12, 31), end, false, [], null));
        Assert.Equal("missing", SeoReviewSchedule.Reason(new(2027, 1, 1), null, true, [], null));
        Assert.Equal("source", SeoReviewSchedule.Reason(new(2027, 1, 1), null, true,
            [new TouristTaxRate { SeasonStart = "12-01", SeasonEnd = "01-31", MaxNights = 4 }], null));
    }

    [Fact]
    public void Action_RejectsPersonalFieldsAndConfirmation()
    {
        var click = new SeoAction(Guid.NewGuid(), "invite_click", "/", "google");
        Assert.Equal(SeoEventType.InviteClick, SeoActions.Parse(click));
        Assert.Null(SeoActions.Parse(click with { Event = "confirmed" }));
        Assert.Null(SeoActions.Parse(click with { Source = "user@example.test" }));
        Assert.Null(SeoActions.Parse(click with { ActionId = Guid.Empty }));
        Assert.Null(SeoActions.Parse(click with { Path = "/?token=guest" }));
    }

    [Theory]
    [InlineData("/pms-ai", true)]
    [InlineData("/p/affitti-brevi/lombardia/como", true)]
    [InlineData("/pms-ai?guest=1", false)]
    [InlineData("/app/admin", false)]
    [InlineData("//other.test/", false)]
    [InlineData("/p/tassa-soggiorno/../../app", false)]
    public void IndexNow_RestrictsPublicPaths(string path, bool allowed) => Assert.Equal(allowed, BingDiscovery.PublicPath(path));

    [Fact]
    public void Bing_PreservesReportingDateAndRejectsBadKeys()
    {
        Assert.False(BingDiscovery.ValidKey("invalid!"));
        Assert.False(BingDiscovery.ValidKey("short"));
        using var sample = JsonDocument.Parse("""{"Date":"/Date(1316156400000-0700)/"}""");
        Assert.Equal(1316156400000L, BingDiscovery.Date(sample.RootElement)?.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task IndexNow_OnlyAcknowledgedChangesAdvanceTheSnapshot()
    {
        var handler = new FakeHost();
        var clock = new Clock();
        var env = new Mock<IHostEnvironment>();
        env.SetupGet(x => x.EnvironmentName).Returns("Production");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Seo:Bing:Site"] = FakeHost.Site,
            ["Seo:Bing:IndexNowEnabled"] = "true",
            ["Seo:Bing:IndexNowKey"] = "test-key-123",
        }).Build();
        byte[]? saved = null;
        var storage = new Mock<IFileStorage>();
        storage.Setup(x => x.PutAsync(StorageBucket.Private, It.IsAny<string>(), It.IsAny<Stream>(), "application/octet-stream", It.IsAny<CancellationToken>()))
            .Callback<StorageBucket, string, Stream, string, CancellationToken>((_, _, stream, _, _) =>
                saved = ((MemoryStream)stream).ToArray()).Returns(Task.CompletedTask);
        storage.Setup(x => x.OpenReadAsync(StorageBucket.Private, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => saved == null ? null : new MemoryStream(saved));
        var links = new PublicSiteLinks(Microsoft.Extensions.Options.Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = FakeHost.Site }));
        var bing = new BingDiscovery(new HttpClient(handler), config, links, env.Object, new EphemeralDataProtectionProvider(), storage.Object, clock);
        await bing.SyncAsync(default);
        Assert.Equal(1, handler.Attempts);
        handler.Status = HttpStatusCode.Accepted;
        await bing.SyncAsync(default);
        await bing.SyncAsync(default);
        Assert.Equal(2, handler.Attempts);
        handler.Removed = true;
        await bing.SyncAsync(default);
        await bing.SyncAsync(default);
        Assert.Equal(3, handler.Attempts);
    }

    private sealed class Clock : TimeProvider
    {
        private int day;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddDays(day++);
    }

    private sealed class FakeHost : HttpMessageHandler
    {
        public const string Site = "https://www.example.test/";
        public int Attempts;
        public bool Removed;
        public HttpStatusCode Status = HttpStatusCode.TooManyRequests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post)
            {
                Attempts++;
                return Task.FromResult(new HttpResponseMessage(Status));
            }
            var path = request.RequestUri!.AbsolutePath;
            var entry = Removed ? "" : $"<url><loc>{Site}pms-ai</loc></url>";
            var body = path switch
            {
                "/indexnow-key.txt" => "test-key-123",
                "/sitemap-site.xml" => $"<urlset xmlns='http://www.sitemaps.org/schemas/sitemap/0.9'>{entry}</urlset>",
                "/sitemap.xml" => "<urlset xmlns='http://www.sitemaps.org/schemas/sitemap/0.9'/>",
                _ => $"<link rel='canonical' href='{Site}pms-ai'><main>Demo</main>",
            };
            return Task.FromResult(new HttpResponseMessage(Removed && path == "/pms-ai" ? HttpStatusCode.Gone : HttpStatusCode.OK)
            {
                Content = new StringContent(body),
            });
        }
    }
}
