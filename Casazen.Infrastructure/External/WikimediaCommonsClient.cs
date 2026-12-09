using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.External;

public sealed record CommonsPhoto(string Title, string ThumbnailUrl, string ImageUrl, int Width, int Height, string Mime, string Author,
    string License, string SourceUrl);

// Wikimedia asks automated clients for a User-Agent that names the tool and a way to reach its owner, and blocks generic ones.
public sealed partial class WikimediaCommonsClient(IHttpClientFactory httpClientFactory, ILogger<WikimediaCommonsClient> logger)
{
    public const string HttpClientName = "WikimediaCommons";
    public const string UserAgent = "CasaZen/1.0 (+https://www.casazen.space)";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    public const string ImageHost = "upload.wikimedia.org";

    private const string Api = "https://commons.wikimedia.org/w/api.php";
    private const int PreviewWidth = 640;
    private const int ImportWidth = 1600;
    private const int MaxAuthor = 200;

    public async Task<IReadOnlyList<CommonsPhoto>> SearchAsync(string query, CancellationToken ct)
    {
        var url = $"{Api}?action=query&format=json&formatversion=2&generator=search&gsrnamespace=6&gsrlimit=30" +
                  $"&gsrsearch={Uri.EscapeDataString(query + " filetype:bitmap")}&prop=imageinfo&iiprop=url|size|mime|extmetadata" +
                  $"&iiurlwidth={PreviewWidth}&iiextmetadatafilter=LicenseShortName|Artist&iiextmetadatalanguage=it";
        using var doc = await GetAsync(url, ct);
        return doc is null ? [] : Photos(doc.RootElement).Take(24).ToList();
    }

    // The licence and the author are read again from Commons at the import: what the browser sent back is never trusted.
    public async Task<CommonsPhoto?> FindAsync(string title, CancellationToken ct)
    {
        if (!title.StartsWith("File:", StringComparison.Ordinal)) return null;
        var url = $"{Api}?action=query&format=json&formatversion=2&titles={Uri.EscapeDataString(title)}&prop=imageinfo" +
                  $"&iiprop=url|size|mime|extmetadata&iiurlwidth={ImportWidth}&iiextmetadatafilter=LicenseShortName|Artist&iiextmetadatalanguage=it";
        using var doc = await GetAsync(url, ct);
        return doc is null ? null : Photos(doc.RootElement).FirstOrDefault(p => p.Title == title);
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

    private static IEnumerable<CommonsPhoto> Photos(JsonElement root)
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
            var source = Text(info, "descriptionurl");
            if (thumb is null || source is null || !IsCommonsImage(thumb) || !source.StartsWith("https://commons.wikimedia.org/", StringComparison.Ordinal))
                continue;
            yield return new CommonsPhoto(title, thumb, thumb, Number(info, "thumbwidth") ?? Number(info, "width") ?? 0,
                Number(info, "thumbheight") ?? Number(info, "height") ?? 0, mime, author.Length > MaxAuthor ? author[..MaxAuthor].TrimEnd() : author,
                license.Trim(), source);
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

    private async Task<JsonDocument?> GetAsync(string url, CancellationToken ct)
    {
        try
        {
            using var response = await Client().GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Wikimedia Commons answered {Status}", (int)response.StatusCode);
                return null;
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Wikimedia Commons is unavailable ({ErrorType})", e.GetType().Name);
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
