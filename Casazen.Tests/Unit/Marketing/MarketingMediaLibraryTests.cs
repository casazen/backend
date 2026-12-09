using System.Net;
using System.Text;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Casazen.Infrastructure.Storage;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public sealed class MarketingMediaLibraryTests : IDisposable
{
    private const string PublicBaseUrl = "https://storage.test/public";

    private static readonly byte[] PngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "casazen-test-marketing-media", Guid.NewGuid().ToString("N"));
    private readonly FileSystemFileStorage _storage;

    public MarketingMediaLibraryTests()
    {
        _storage = new FileSystemFileStorage(Options.Create(new StorageOptions
        {
            Provider = StorageOptions.FileSystemProvider,
            PublicBaseUrl = PublicBaseUrl,
            FileSystem = new FileSystemStorageOptions { RootPath = _root },
        }), NullLogger<FileSystemFileStorage>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private MarketingMediaLibrary Library(MarketingContentStudioTests.Seed seed, Func<HttpRequestMessage, HttpResponseMessage>? commons = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(WikimediaCommonsClient.HttpClientName))
            .Returns(() => new HttpClient(new Handler(commons ?? (_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))));
        return new MarketingMediaLibrary(seed.Db, _storage, new WikimediaCommonsClient(factory.Object, NullLogger<WikimediaCommonsClient>.Instance),
            TimeProvider.System, NullLogger<MarketingMediaLibrary>.Instance, new MarketingContentStudioTests.Flags(FeatureFlags.MarketingMediaLibrary));
    }

    [Fact]
    public async Task Upload_APng_IsStoredInTheOrgFolderAndListedWithTheBrandColour()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var library = Library(seed);
        var scope = new HostScope(seed.OrgId);

        var item = await library.UploadAsync(scope, "promo", PngBytes, seed.Property.Id, "  Sconto autunno  ", "auth0|host", default);
        var list = await library.ListAsync(scope, default);

        Assert.Equal("image/png", item.ContentType);
        Assert.Equal((1, 1), (item.Width, item.Height));
        Assert.Equal("Sconto autunno", item.Title);
        Assert.StartsWith($"{PublicBaseUrl}/orgs/{seed.OrgId}/marketing/media/promo-", item.Url);
        Assert.Equal(item.Id, Assert.Single(list.Items).Id);
        Assert.Matches("^#[0-9a-fA-F]{6}$", list.BrandColor);
    }

    [Theory]
    [InlineData("gif")]
    [InlineData("text")]
    [InlineData("empty")]
    public async Task Upload_AFileThatIsNotAJpegOrAPng_IsRefused(string kind)
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        byte[] content = kind switch
        {
            "gif" => Encoding.ASCII.GetBytes("GIF89a\x01\x00\x01\x00\x00\x00\x00;"),
            "text" => Encoding.UTF8.GetBytes("<svg onload=alert(1)>"),
            _ => [],
        };

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() =>
            Library(seed).UploadAsync(new HostScope(seed.OrgId), "upload", content, null, null, "auth0|host", default));

        Assert.Equal("marketing_media_file_invalid", refused.Code);
        Assert.Empty(await seed.Db.MarketingMediaItems.ToListAsync());
    }

    [Fact]
    public async Task Upload_AKindThePersonCannotUpload_OrForAHomeOutOfReach_IsRefused()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var library = Library(seed);

        var place = await Assert.ThrowsAsync<DomainRuleException>(() =>
            library.UploadAsync(new HostScope(seed.OrgId), "place", PngBytes, null, null, "auth0|host", default));
        var foreign = await Assert.ThrowsAsync<DomainRuleException>(() =>
            library.UploadAsync(new HostScope(seed.OrgId, OwnerId: "altro"), "upload", PngBytes, seed.Property.Id, null, "auth0|altro", default));

        Assert.Equal("marketing_media_kind_invalid", place.Code);
        Assert.Equal("property_not_found", foreign.Code);
    }

    [Fact]
    public async Task Upload_PastTheLimitOfTheLibrary_IsRefused()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        seed.Db.MarketingMediaItems.AddRange(Enumerable.Range(0, MarketingMediaLimits.MaxItems).Select(i => new MarketingMediaItem
        {
            OrgId = seed.OrgId,
            Kind = "upload",
            Url = $"{PublicBaseUrl}/x/{i}.png",
            StorageKey = $"x/{i}.png",
            ContentType = "image/png",
        }));
        await seed.Db.SaveChangesAsync();

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() =>
            Library(seed).UploadAsync(new HostScope(seed.OrgId), "upload", PngBytes, null, null, "auth0|host", default));

        Assert.Equal("marketing_media_limit", refused.Code);
    }

    [Fact]
    public async Task ImageAndDelete_OnlyReachImagesOfTheCallersLibrary()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var library = Library(seed);
        var scope = new HostScope(seed.OrgId);
        var item = await library.UploadAsync(scope, "upload", PngBytes, seed.Property.Id, null, "auth0|host", default);

        var (content, type) = await library.ImageAsync(scope, item.Url, default);
        await using (content)
            Assert.Equal("image/png", type);
        await Assert.ThrowsAsync<NotFoundException>(() => library.ImageAsync(new HostScope(Guid.NewGuid()), item.Url, default));
        await Assert.ThrowsAsync<NotFoundException>(() => library.ImageAsync(new HostScope(seed.OrgId, OwnerId: "altro"), item.Url, default));
        await Assert.ThrowsAsync<NotFoundException>(() => library.ImageAsync(scope, "https://tracker.example/p.png", default));
        await Assert.ThrowsAsync<NotFoundException>(() => library.DeleteAsync(new HostScope(Guid.NewGuid()), item.Id, default));

        await library.DeleteAsync(scope, item.Id, default);

        Assert.Empty((await library.ListAsync(scope, default)).Items);
        Assert.NotNull((await seed.Db.MarketingMediaItems.SingleAsync()).DeletedAt);
        await Assert.ThrowsAsync<NotFoundException>(() => library.ImageAsync(scope, item.Url, default));
    }

    [Fact]
    public async Task ImportPlace_ReadsTheLicenceFromCommonsAndKeepsTheCredit()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var requests = new List<Uri>();
        var library = Library(seed, request =>
        {
            requests.Add(request.RequestUri!);
            return request.RequestUri!.Host == WikimediaCommonsClient.ImageHost
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(PngBytes) }
                : Json(CommonsAnswer("CC BY-SA 4.0", "image/png"));
        });

        var item = await library.ImportPlaceAsync(new HostScope(seed.OrgId), "File:Lucca Mura.png", null, "auth0|host", default);
        var again = await library.ImportPlaceAsync(new HostScope(seed.OrgId), "File:Lucca Mura.png", null, "auth0|host", default);

        Assert.Equal("place", item.Kind);
        Assert.Equal("Mario Rossi / Wikimedia Commons", item.Credit);
        Assert.Equal("CC BY-SA 4.0", item.License);
        Assert.Equal("https://commons.wikimedia.org/wiki/File:Lucca_Mura.png", item.SourceUrl);
        Assert.Equal(item.Id, again.Id);
        Assert.All(requests, uri => Assert.Equal(Uri.UriSchemeHttps, uri.Scheme));
        Assert.Contains("iiurlwidth=3840", requests[0].Query);
    }

    [Fact]
    public async Task ImportPlace_APhotoWithANonCommercialLicence_IsUnavailable()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var library = Library(seed, _ => Json(CommonsAnswer("CC BY-NC-SA 4.0", "image/png")));

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() =>
            library.ImportPlaceAsync(new HostScope(seed.OrgId), "File:Lucca Mura.png", null, "auth0|host", default));

        Assert.Equal("marketing_place_photo_unavailable", refused.Code);
    }

    [Theory]
    [InlineData("a")]
    [InlineData(" ")]
    public async Task SearchPlaces_ATooShortQuery_IsRefused(string query)
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;

        var refused = await Assert.ThrowsAsync<DomainRuleException>(() => Library(seed).SearchPlacesAsync(query, default));

        Assert.Equal("marketing_place_query_invalid", refused.Code);
    }

    [Fact]
    public async Task SearchPlaces_KeepsOnlyReusableBitmapsWithAnAuthorUnlessInThePublicDomain()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        var answer = Pages(
            Page(1, "File:Ok.jpg", "image/jpeg", "CC BY 4.0", "<a href=\"//commons.wikimedia.org/wiki/User:Anna\">Anna &amp; Co</a>"),
            Page(2, "File:Nc.jpg", "image/jpeg", "CC BY-NC 2.0", "Bob"),
            Page(3, "File:Nd.jpg", "image/jpeg", "CC BY-ND 4.0", "Bob"),
            Page(4, "File:Svg.svg", "image/svg+xml", "CC0", ""),
            Page(5, "File:Anon.jpg", "image/jpeg", "CC BY-SA 3.0", ""),
            Page(6, "File:Pd.jpg", "image/jpeg", "Public domain", ""));
        HttpRequestMessage? sent = null;
        var library = Library(seed, request =>
        {
            sent = request;
            return Json(answer);
        });

        var photos = await library.SearchPlacesAsync("Lucca mura", default);

        Assert.Equal(["File:Ok.jpg", "File:Pd.jpg"], photos.Select(p => p.Title));
        Assert.Equal("Anna & Co / Wikimedia Commons", photos[0].Credit);
        Assert.Equal((4000, 2667), (photos[0].Width, photos[0].Height));
        Assert.Equal("https://upload.wikimedia.org/wikipedia/commons/a/ab/Ok.jpg", photos[0].ImageUrl);
        Assert.Equal("none", photos[0].Quality);
        Assert.Contains("filetype%3Abitmap%20filew%3A%3E1919", sent!.RequestUri!.Query);
    }

    [Fact]
    public async Task SearchPlaces_SearchesTheCommonsCategoryOfTheWikidataPlaceBeforeFreeText()
    {
        var seed = await MarketingContentStudioTests.SeedAsync();
        await using var _ = seed.Db;
        const string entities = """
            {"entities":{"Q1":{"labels":{"it":{"value":"Alberobello"}},"claims":{
              "P373":[{"mainsnak":{"datavalue":{"value":"Alberobello"}}}],
              "P625":[{"mainsnak":{"datavalue":{"value":{"latitude":40.7833,"longitude":17.2333}}}}]}}}}
            """;
        var searches = new List<string>();
        var library = Library(seed, request =>
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            if (request.RequestUri.Host == "www.wikidata.org")
                return Json(query.Contains("wbsearchentities") ? """{"search":[{"id":"Q1"}]}""" : entities);
            lock (searches) searches.Add(query);
            return Json(Pages(Enumerable.Range(1, 10).Select(i => Page(i, $"File:Trulli {i}.jpg", "image/jpeg", "CC BY-SA 4.0", "Anna")).ToArray()));
        });

        var photos = await library.SearchPlacesAsync("Alberobello", default);

        Assert.Equal(10, photos.Count);
        Assert.Contains(searches, q => q.Contains("gsrsearch=deepcategory:\"Views of Alberobello\" filetype:bitmap"));
        Assert.Contains(searches, q => q.Contains("gsrsearch=deepcategory:\"Alberobello\" incategory:Featured_pictures_on_Wikimedia_Commons"));
        Assert.Contains(searches, q => q.Contains("gsrsearch=\"Alberobello\" nearcoord:5km,40.7833,17.2333"));
        Assert.DoesNotContain(searches, q => q.Contains("gsrsearch=Alberobello"));
    }

    [Theory]
    [InlineData("CC0", true)]
    [InlineData("Public domain", true)]
    [InlineData("PD-old-70", true)]
    [InlineData("CC BY 4.0", true)]
    [InlineData("CC BY-SA 3.0", true)]
    [InlineData("CC-BY-SA-3.0-DE", true)]
    [InlineData("CC BY-SA 2.5 IT", true)]
    [InlineData("CC BY-NC 4.0", false)]
    [InlineData("CC BY-NC-SA 2.0", false)]
    [InlineData("CC BY-ND 4.0", false)]
    [InlineData("GFDL", false)]
    [InlineData("Copyrighted free use", false)]
    public void IsReusable_AcceptsOnlyLicencesThatAllowAdvertisingWithACredit(string license, bool expected) =>
        Assert.Equal(expected, WikimediaCommonsClient.IsReusable(license));

    [Fact]
    public void PlainText_KeepsOnlyTheWordsOfTheAuthorHtml() =>
        Assert.Equal("Anna Bianchi & Co", WikimediaCommonsClient.PlainText("<span><a href=\"x\">Anna  Bianchi</a>\n &amp; Co</span>"));

    [Fact]
    public void ClientIdentifiesCasaZenAsWikimediaAsks() =>
        Assert.Matches(@"^CasaZen/\d+\.\d+ \(\+https://", WikimediaCommonsClient.UserAgent);

    private static string CommonsAnswer(string license, string mime) => Pages(Page(1, "File:Lucca Mura.png", mime, license, "Mario Rossi"));

    private static string Pages(params string[] pages) => "{\"query\":{\"pages\":[" + string.Join(",", pages) + "]}}";

    private static string Page(int index, string title, string mime, string license, string artist)
    {
        var name = title["File:".Length..].Replace(' ', '_');
        var info = new
        {
            url = $"https://upload.wikimedia.org/wikipedia/commons/a/ab/{name}",
            thumburl = $"https://upload.wikimedia.org/wikipedia/commons/thumb/a/ab/{name}/640px-{name}",
            thumbwidth = 640,
            thumbheight = 427,
            width = 4000,
            height = 2667,
            mime,
            descriptionurl = $"https://commons.wikimedia.org/wiki/{title.Replace(' ', '_')}",
            extmetadata = new { LicenseShortName = new { value = license }, Artist = new { value = artist } },
        };
        return System.Text.Json.JsonSerializer.Serialize(new { index, title, imageinfo = new[] { info } });
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
