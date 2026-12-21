using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using Casazen.Core.Services;
using Casazen.Infrastructure.Email;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Casazen.Infrastructure.SiteProfile.Services.SearchConsole;

public sealed record BingPage(string Path, DateTimeOffset? Date, long? Clicks, long? Impressions);
public sealed record BingCrawl(DateTimeOffset? Date, long? Crawled, long? Errors, long? ClientErrors, long? ServerErrors, long? Blocked);
public sealed record BingIssue(string Path, long? HttpCode, long? Issues);
public sealed record BingSnapshot(string State, DateTimeOffset? Attempt, DateTimeOffset? Updated,
    BingPage[] Pages, BingCrawl[] Crawl, BingIssue[] Issues, string Notification, int Accepted, Dictionary<string, string> Versions);

public sealed class BingDiscovery(HttpClient http, IConfiguration config, PublicSiteLinks links, IHostEnvironment env,
    IDataProtectionProvider protection, IFileStorage storage, TimeProvider clock)
{
    private readonly IDataProtector protector = protection.CreateProtector("CasaZen.Bing.v1");
    private readonly string? apiKey = config["Seo:Bing:ApiKey"];
    private readonly string? key = config["Seo:Bing:IndexNowKey"];
    private readonly Uri? site = Uri.TryCreate(links.TryPublicPage("/"), UriKind.Absolute, out var u) &&
        SearchInventory.IsPropertyOf(config["Seo:Bing:Site"] ?? "", u) && config["Seo:Bing:Site"] == u.AbsoluteUri &&
        !u.Host.EndsWith(".vercel.app", StringComparison.Ordinal) ? u : null;
    private bool Enabled => env.IsProduction() && site != null;
    private bool Notify => Enabled && config.GetValue<bool>("Seo:Bing:IndexNowEnabled") && ValidKey(key) && key != apiKey;
    public static bool ValidKey(string? value) => value != null && Regex.IsMatch(value, @"\A[A-Za-z0-9-]{8,128}\z");
    private string FileKey => "platform/bing/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(site!.AbsoluteUri))) + ".bin";

    private async Task<BingSnapshot> LoadAsync(CancellationToken ct)
    {
        if (Enabled && (Notify || !string.IsNullOrWhiteSpace(apiKey)))
        {
            await using var stream = await storage.OpenReadAsync(StorageBucket.Private, FileKey, ct);
            if (stream != null)
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, ct);
                return JsonSerializer.Deserialize<BingSnapshot>(protector.Unprotect(buffer.ToArray())) ?? throw new JsonException();
            }
        }
        return new("pending", null, null, [], [], [], "pending", 0, []);
    }

    public async Task<object> ReportAsync(CancellationToken ct)
    {
        var data = await LoadAsync(ct);
        bool connected = Enabled && !string.IsNullOrWhiteSpace(apiKey);
        return new
        {
            State = connected ? data.State : string.IsNullOrWhiteSpace(apiKey) ? "disconnected" : "configuration",
            data.Attempt,
            Updated = connected ? data.Updated : null,
            Pages = connected ? data.Pages : [],
            Crawl = connected ? data.Crawl : [],
            Issues = connected ? data.Issues : [],
            Notification = Notify ? data.Notification : config.GetValue<bool>("Seo:Bing:IndexNowEnabled") ? "configuration" : "disabled",
            Accepted = Notify ? data.Accepted : 0,
        };
    }

    public async Task SyncAsync(CancellationToken ct)
    {
        if (!Enabled || (!Notify && string.IsNullOrWhiteSpace(apiKey))) return;
        var data = await LoadAsync(ct);
        var now = clock.GetUtcNow();
        if (data.Attempt > now.AddHours(-2)) return;
        data = data with { Attempt = now, Accepted = 0 };
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(10));
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            try
            {
                var pages = await FetchAsync("GetPageStats", budget.Token);
                var crawl = await FetchAsync("GetCrawlStats", budget.Token);
                var issues = await FetchAsync("GetCrawlIssues", budget.Token);
                data = data with
                {
                    State = "ready",
                    Updated = now,
                    Pages = pages.Where(r => Path(r, "Query") != null).Select(r =>
                        new BingPage(Path(r, "Query")!, Date(r), Number(r, "Clicks"), Number(r, "Impressions"))).ToArray(),
                    Crawl = crawl.Select(r => new BingCrawl(Date(r), Number(r, "CrawledPages"), Number(r, "CrawlErrors"),
                        Number(r, "Code4xx"), Number(r, "Code5xx"), Number(r, "BlockedByRobotsTxt"))).ToArray(),
                    Issues = issues.Where(r => Path(r, "Url") != null).Select(r =>
                        new BingIssue(Path(r, "Url")!, Number(r, "HttpCode"), Number(r, "Issues"))).ToArray(),
                };
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Raw exception messages may contain the Bing key in a request URI.
                data = data with { State = Failure(ex) };
            }
        }
        if (Notify)
        {
            try { data = await PublishAsync(data, budget.Token); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { data = data with { Notification = Failure(ex) }; }
        }
        await using var output = new MemoryStream(protector.Protect(JsonSerializer.SerializeToUtf8Bytes(data)));
        await storage.PutAsync(StorageBucket.Private, FileKey, output, "application/octet-stream", ct);
    }

    private static string Failure(Exception ex) => ex is HttpRequestException request ? request.StatusCode switch
    {
        HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "permission",
        HttpStatusCode.TooManyRequests => "quota",
        _ => "error",
    } : "error";

    private async Task<JsonElement[]> FetchAsync(string method, CancellationToken ct)
    {
        var endpoint = $"https://www.bing.com/webmaster/api.svc/json/{method}?siteUrl={Uri.EscapeDataString(site!.AbsoluteUri)}&apikey={Uri.EscapeDataString(apiKey!)}";
        using var response = await http.GetAsync(endpoint, ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return body.GetProperty("d").EnumerateArray().ToArray();
    }

    private static long? Number(JsonElement row, string field) =>
        row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n : null;

    public static DateTimeOffset? Date(JsonElement row)
    {
        if (!row.TryGetProperty("Date", out var value) || value.ValueKind != JsonValueKind.String) return null;
        var match = Regex.Match(value.GetString()!, @"^/Date\((\d{1,13})(?:[+-]\d{4})?\)/$");
        return match.Success ? DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(match.Groups[1].Value))
            : value.TryGetDateTimeOffset(out var instant) ? instant : null;
    }

    private string? Path(JsonElement row, string field) =>
        row.TryGetProperty(field, out var value) && Uri.TryCreate(value.GetString(), UriKind.Absolute, out var uri)
        && uri.AbsoluteUri == new Uri(site!, uri.AbsolutePath).AbsoluteUri && PublicPath(uri.AbsolutePath) ? uri.AbsolutePath : null;

    public static bool PublicPath(string path) => Regex.IsMatch(path,
        @"\A/(?:affitti-brevi|affitti-lunghi|pms-ai|channel-manager-case-vacanze|funzionalita|per-i-fornitori|chi-siamo|search|guida/[a-z0-9-]+\.html|p/affitti-brevi(?:/[a-z0-9-]+/[a-z0-9-]+)?|p/tassa-soggiorno/[a-z0-9-]+)?\z");

    public static string? Version(Uri url, string html)
    {
        using var doc = new HtmlParser().ParseDocument(html);
        var canonical = doc.QuerySelectorAll("link[rel=canonical]");
        if (canonical.Length != 1 || canonical[0].GetAttribute("href") != url.AbsoluteUri ||
            doc.QuerySelectorAll("meta[name=robots],meta[name=bingbot]").Any(m =>
                Regex.IsMatch(m.GetAttribute("content") ?? "", @"\b(noindex|none)\b", RegexOptions.IgnoreCase))) return null;
        var main = doc.QuerySelector("main") ?? doc.QuerySelector("article");
        if (main == null || string.IsNullOrWhiteSpace(main.TextContent)) return null;
        var content = new[] { doc.Title, doc.QuerySelector("meta[name=description]")?.GetAttribute("content"),
            Regex.Replace(main.TextContent, @"\s+", " ").Trim(), string.Join("\n", main.QuerySelectorAll("a[href]").Select(a => a.GetAttribute("href"))) };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", content))));
    }

    private async Task<BingSnapshot> PublishAsync(BingSnapshot data, CancellationToken ct)
    {
        var verification = new Uri(site!, "/indexnow-key.txt");
        if ((await http.GetStringAsync(verification, ct)).Trim() != key) return data with { Notification = "configuration" };
        var targets = new HashSet<string>();
        foreach (bool editorial in new[] { false, true })
        {
            var xml = await http.GetStringAsync(new Uri(site!, editorial ? "/sitemap.xml" : "/sitemap-site.xml"), ct);
            targets.UnionWith(SearchInventory.Parse(xml, site!, editorial).Where(PublicPath));
        }
        var changes = new Dictionary<string, string?>();
        bool partial = false;
        foreach (string path in targets.Union(data.Versions.Keys).Where(PublicPath))
        {
            var url = new Uri(site!, path);
            using var page = await http.GetAsync(url, ct);
            if (!targets.Contains(path))
            {
                if (page.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) changes[path] = null;
                else if (!page.IsSuccessStatusCode) partial = true;
                continue;
            }
            if (page.StatusCode != HttpStatusCode.OK || page.Headers.TryGetValues("X-Robots-Tag", out var rules)
                && rules.Any(r => Regex.IsMatch(r, @"\b(noindex|none)\b", RegexOptions.IgnoreCase)))
            {
                partial = true;
                continue;
            }
            var hash = Version(url, await page.Content.ReadAsStringAsync(ct));
            if (hash == null) partial = true;
            else if (data.Versions.GetValueOrDefault(path) != hash) changes[path] = hash;
            if (changes.Count >= 1000) break;
        }
        if (changes.Count == 0) return data with { Notification = partial ? "partial" : "unchanged" };
        var body = new { host = site!.Host, key, keyLocation = verification.AbsoluteUri, urlList = changes.Keys.Select(p => new Uri(site, p).AbsoluteUri) };
        using var result = await http.PostAsJsonAsync("https://api.indexnow.org/indexnow", body, ct);
        result.EnsureSuccessStatusCode();
        if (result.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Accepted)) return data with { Notification = "error" };
        foreach (var (path, hash) in changes)
        {
            if (hash == null) data.Versions.Remove(path);
            else data.Versions[path] = hash;
        }
        return data with { Notification = partial ? "partial" : "accepted", Accepted = changes.Count };
    }
}
