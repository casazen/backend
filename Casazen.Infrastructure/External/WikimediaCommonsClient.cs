using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.External;

public sealed record CommonsPhoto(string Title, string ThumbnailUrl, string ImageUrl, string OriginalUrl, int Width, int Height, string Mime,
    string Author, string License, string SourceUrl, IReadOnlyList<string> Categories, CommonsAssessment Assessment);

// Wikimedia asks automated clients for a User-Agent that names the tool and a way to reach its owner, and blocks generic ones.
public sealed partial class WikimediaCommonsClient(IHttpClientFactory httpClientFactory, ILogger<WikimediaCommonsClient> logger,
    IMemoryCache? cache = null)
{
    public const string HttpClientName = "WikimediaCommons";
    public const string UserAgent = "CasaZen/1.1 (+https://www.casazen.space; place photo search) dotnet-httpclient";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    public const string ImageHost = "upload.wikimedia.org";

    private const string Api = "https://commons.wikimedia.org/w/api.php";
    private const string WikidataApi = "https://www.wikidata.org/w/api.php";
    private static readonly TimeSpan WikidataBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SearchCache = TimeSpan.FromHours(6);
    private const int SearchLimit = 50;
    private const int WikidataCandidates = 3;

    // Wikimedia renders and caches thumbnails only at standard widths (500, 1920, 3840, ...): other widths are throttled.
    private const int PreviewWidth = 500;
    public static readonly int[] ImportWidths = [CommonsPlacePhotos.UltraHdLong, CommonsPlacePhotos.FullHdLong];
    private const int MaxAuthor = 200;
    private const string Metadata = "LicenseShortName|Artist|Categories|Assessments";

    public async Task<IReadOnlyList<CommonsPhoto>> SearchAsync(string query, CancellationToken ct)
    {
        var text = CommonsPlacePhotos.Words(query);
        if (text.Length == 0) return [];
        var key = $"commons-place-photos:{text.ToLowerInvariant()}";
        if (cache?.TryGetValue(key, out IReadOnlyList<CommonsPhoto>? cached) == true && cached is not null) return cached;

        var place = await FindPlaceAsync(text, ct);
        var hits = new List<PlacePhotoHit>();
        var answered = false;
        if (place is not null)
        {
            var image = place.Image is { } file ? PhotosAsync(TitleUrl($"File:{file}", PreviewWidth), ct) : Task.FromResult<List<CommonsPhoto>?>(null);
            var searches = CommonsPlacePhotos.PlaceQueries(place).Select(q => (q.Origin, Task: PhotosAsync(SearchUrl(q.Search), ct))).ToList();
            await Task.WhenAll(searches.Select(s => s.Task).Append(image));
            answered = image.Result is not null || searches.Any(s => s.Task.Result is not null);
            hits.AddRange((image.Result ?? []).Select((p, i) => new PlacePhotoHit(p, PlacePhotoOrigin.PlaceImage, i)));
            foreach (var (origin, task) in searches)
                hits.AddRange((task.Result ?? []).Select((p, i) => new PlacePhotoHit(p, origin, i)));
        }
        // Free text is the fallback only: it is where the footballers, the maps and the namesakes of a town come from.
        var names = CommonsPlacePhotos.NamesOf(place);
        if (CommonsPlacePhotos.Rank(hits, names).Count < CommonsPlacePhotos.EnoughPlaceResults)
        {
            var searches = CommonsPlacePhotos.TextQueries(text).Select(q => PhotosAsync(SearchUrl(q.Search), ct)).ToList();
            await Task.WhenAll(searches);
            answered |= searches.Any(s => s.Result is not null);
            foreach (var task in searches)
                hits.AddRange((task.Result ?? []).Select((p, i) => new PlacePhotoHit(p, PlacePhotoOrigin.Text, i)));
        }

        var ranked = CommonsPlacePhotos.Rank(hits, names);
        if (answered) cache?.Set(key, (IReadOnlyList<CommonsPhoto>)ranked, SearchCache);
        return ranked;
    }

    // The licence and the author are read again from Commons at the import: what the browser sent back is never trusted.
    public async Task<CommonsPhoto?> FindAsync(string title, int width, CancellationToken ct)
    {
        if (!title.StartsWith("File:", StringComparison.Ordinal)) return null;
        var photos = await PhotosAsync(TitleUrl(title, width), ct);
        return photos?.FirstOrDefault(p => p.Title == title);
    }

    private async Task<WikidataPlace?> FindPlaceAsync(string text, CancellationToken ct)
    {
        var search = $"{WikidataApi}?action=wbsearchentities&format=json&language=it&uselang=it&type=item&limit=5&search={Uri.EscapeDataString(text)}";
        List<string> ids;
        using (var found = await GetAsync(search, ct, WikidataBudget))
        {
            if (found is null) return null;
            ids = CommonsPlacePhotos.SearchIds(found.RootElement).Take(WikidataCandidates).ToList();
        }
        if (ids.Count == 0) return null;
        var entities = $"{WikidataApi}?action=wbgetentities&format=json&props=claims|labels&languages=it|en&ids={string.Join('|', ids)}";
        using var doc = await GetAsync(entities, ct, WikidataBudget);
        return doc is null ? null : CommonsPlacePhotos.PlaceOf(doc.RootElement, ids);
    }

    private static string SearchUrl(string search) =>
        $"{Api}?action=query&format=json&formatversion=2&generator=search&gsrnamespace=6&gsrlimit={SearchLimit}" +
        $"&gsrsearch={Uri.EscapeDataString(search)}&prop=imageinfo&iiprop=url|size|mime|extmetadata" +
        $"&iiurlwidth={PreviewWidth}&iiextmetadatafilter={Metadata}&iiextmetadatalanguage=it";

    private static string TitleUrl(string title, int width) =>
        $"{Api}?action=query&format=json&formatversion=2&titles={Uri.EscapeDataString(title)}&prop=imageinfo" +
        $"&iiprop=url|size|mime|extmetadata&iiurlwidth={width}&iiextmetadatafilter={Metadata}&iiextmetadatalanguage=it";

    private async Task<List<CommonsPhoto>?> PhotosAsync(string url, CancellationToken ct)
    {
        using var doc = await GetAsync(url, ct);
        return doc is null ? null : Photos(doc.RootElement).ToList();
    }

    public async Task<byte[]?> DownloadAsync(CommonsPhoto photo, long maxBytes, CancellationToken ct)
    {
        if (!Uri.TryCreate(photo.ImageUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host != ImageHost)
            return null;
        try
        {
            using var response = await Client().GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > maxBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
        catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Wikimedia Commons image download failed ({ErrorType})", e.GetType().Name);
            return null;
        }
    }

    // Only licences that allow reuse in advertising with a credit: CC0, public domain, CC BY and CC BY-SA. Non-commercial and no-derivatives
    // licences are left out, since a promotional post is commercial and may be cropped.
    public static bool IsReusable(string license)
    {
        var text = license.Trim().ToUpperInvariant();
        if (text.Contains("NC", StringComparison.Ordinal) && NonCommercial().IsMatch(text)) return false;
        if (NoDerivatives().IsMatch(text)) return false;
        return text.StartsWith("CC0", StringComparison.Ordinal) || text.StartsWith("PUBLIC DOMAIN", StringComparison.Ordinal) ||
               text.StartsWith("PD", StringComparison.Ordinal) || Attribution().IsMatch(text);
    }

    internal static IEnumerable<CommonsPhoto> Photos(JsonElement root)
    {
        if (!root.TryGetProperty("query", out var query) || !query.TryGetProperty("pages", out var pages) || pages.ValueKind != JsonValueKind.Array)
            yield break;
        var ordered = pages.EnumerateArray()
            .OrderBy(p => p.TryGetProperty("index", out var index) && index.ValueKind == JsonValueKind.Number ? index.GetInt32() : int.MaxValue);
        foreach (var page in ordered)
        {
            if (Text(page, "title") is not { } title || !page.TryGetProperty("imageinfo", out var infos) || infos.ValueKind != JsonValueKind.Array ||
                infos.GetArrayLength() == 0) continue;
            var info = infos[0];
            var mime = Text(info, "mime");
            if (mime is not ("image/jpeg" or "image/png")) continue;
            var meta = info.TryGetProperty("extmetadata", out var extmetadata) ? extmetadata : default;
            var license = MetaValue(meta, "LicenseShortName");
            if (license is null || !IsReusable(license)) continue;
            var author = PlainText(MetaValue(meta, "Artist"));
            var publicDomain = license.StartsWith("PD", StringComparison.OrdinalIgnoreCase) || license.StartsWith("Public domain", StringComparison.OrdinalIgnoreCase) ||
                               license.StartsWith("CC0", StringComparison.OrdinalIgnoreCase);
            if (author.Length == 0 && !publicDomain) continue;
            var thumb = Text(info, "thumburl") ?? Text(info, "url");
            var original = Text(info, "url");
            var source = Text(info, "descriptionurl");
            if (thumb is null || original is null || source is null || !IsCommonsImage(thumb) || !IsCommonsImage(original) ||
                !source.StartsWith("https://commons.wikimedia.org/", StringComparison.Ordinal))
                continue;
            var categories = (MetaValue(meta, "Categories") ?? string.Empty)
                .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            yield return new CommonsPhoto(title, thumb, thumb, original, Number(info, "width") ?? 0, Number(info, "height") ?? 0, mime,
                author.Length > MaxAuthor ? author[..MaxAuthor].TrimEnd() : author, license.Trim(), source, categories,
                CommonsPlacePhotos.AssessmentOf(MetaValue(meta, "Assessments")));
        }
    }

    private static bool IsCommonsImage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host == ImageHost;

    private static string? MetaValue(JsonElement meta, string key) =>
        meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty(key, out var entry) ? Text(entry, "value") : null;

    // The author field of Commons is HTML (a link to the user page, sometimes a whole table): only its words are kept.
    internal static string PlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = WebUtility.HtmlDecode(Tags().Replace(html, " "));
        return Spaces().Replace(text, " ").Trim();
    }

    private static string? Text(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(key, out var child) && child.ValueKind == JsonValueKind.String ? child.GetString() : null;

    private static int? Number(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(key, out var child) && child.ValueKind == JsonValueKind.Number && child.TryGetInt32(out var number) ? number : null;

    private HttpClient Client() => httpClientFactory.CreateClient(HttpClientName);

    private async Task<JsonDocument?> GetAsync(string url, CancellationToken ct, TimeSpan? budget = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (budget is { } time) limit.CancelAfter(time);
        try
        {
            using var response = await Client().GetAsync(url, limit.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Wikimedia answered {Status} to {Host}", (int)response.StatusCode, response.RequestMessage?.RequestUri?.Host);
                return null;
            }
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            return await JsonDocument.ParseAsync(stream, cancellationToken: limit.Token);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Wikimedia is unavailable ({ErrorType})", e.GetType().Name);
            return null;
        }
    }

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"(^|[\s-])NC([\s-]|$)")]
    private static partial Regex NonCommercial();

    [GeneratedRegex(@"(^|[\s-])ND([\s-]|$)")]
    private static partial Regex NoDerivatives();

    [GeneratedRegex(@"^CC[\s-]BY([\s-]SA)?([\s-]\d(\.\d)?)?([\s-][A-Z]{2,3})?$")]
    private static partial Regex Attribution();
}
