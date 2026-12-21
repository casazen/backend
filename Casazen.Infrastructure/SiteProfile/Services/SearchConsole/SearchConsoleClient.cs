using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.SiteProfile.Contracts;
using Casazen.Core.SiteProfile.Options;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.SiteProfile.Services.SearchConsole;

public sealed class SearchConsoleClient(HttpClient http, ISearchConsoleAccess access, IOptions<SearchConsoleOptions> options)
{
    private const int RowLimit = 25000;
    private readonly string property = options.Value.Property ?? "";

    public async Task<HashSet<string>> SitemapAsync(Uri origin, bool editorial, CancellationToken ct)
    {
        var url = new Uri(origin, editorial ? "/sitemap.xml" : "/sitemap-site.xml");
        using var response = await http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        return SearchInventory.Parse(await response.Content.ReadAsStringAsync(ct), origin, editorial);
    }

    private async Task<T> PostAsync<T>(string endpoint, object payload, CancellationToken ct) where T : class
    {
        var token = await access.GetTokenAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = JsonContent.Create(payload);
            using var response = await http.SendAsync(request, ct);
            if ((response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) && attempt < 2)
            {
                var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1 << attempt);
                if (delay > TimeSpan.FromSeconds(15)) response.EnsureSuccessStatusCode();
                await Task.Delay(delay, ct);
                continue;
            }
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new JsonException();
        }
    }

    public async Task<SearchInspection> InspectAsync(string url, DateTimeOffset now, CancellationToken ct)
    {
        var data = await PostAsync<InspectionResponse>("https://searchconsole.googleapis.com/v1/urlInspection/index:inspect",
            new { inspectionUrl = url, siteUrl = property, languageCode = "en-US" }, ct);
        var result = data.InspectionResult ?? throw new JsonException();
        var index = result.IndexStatusResult ?? throw new JsonException();
        var link = Uri.TryCreate(result.InspectionResultLink, UriKind.Absolute, out var u)
            && u.Scheme == "https" && u.Host == "search.google.com" && u.UserInfo.Length == 0 ? u.AbsoluteUri : null;
        return new SearchInspection(Classify(index.Verdict, index.CoverageState), index.CoverageState, now,
            index.LastCrawlTime, index.GoogleCanonical, index.UserCanonical, link);
    }

    public static string Classify(string? verdict, string? reason) => (verdict, reason) switch
    {
        ("PASS", _) => "indexed",
        (_, "URL is unknown to Google") => "unknown",
        (_, "Page with redirect") => "redirect",
        (_, "Crawled - currently not indexed") => "crawled",
        (_, "Discovered - currently not indexed") => "discovered",
        ("FAIL" or "NEUTRAL" or "PARTIAL", _) => "excluded",
        _ => "unavailable",
    };

    public static string Intent(string query)
    {
        string q = query.ToLowerInvariant();
        if (Regex.IsMatch(q, "casa[ -]?zen")) return "brand";
        if (Regex.IsMatch(q, @"\b(pms|gestionale|software|channel manager|booking engine)\b")) return "software";
        if (Regex.IsMatch(q, @"\b(cin|istat|alloggiati|tassa|imposta|normativa|adempimenti|scia)\b")) return "guides";
        if (Regex.IsMatch(q, @"\b(hotel|appartament[oi]|dormire|cas[ae] vacanz[ae]|agriturismo|pernottamento)\b")) return "stays";
        return "other";
    }

    public async Task<SearchWindow> WindowAsync(Uri origin, DateOnly end, string market, CancellationToken ct)
    {
        var start = end.AddDays(-27);
        async Task<Row[]> Read(string[] dimensions)
        {
            var body = new Dictionary<string, object>
            {
                ["startDate"] = start,
                ["endDate"] = end,
                ["dimensions"] = dimensions,
                ["rowLimit"] = RowLimit,
                ["type"] = "web",
                ["dataState"] = "final",
            };
            if (market == "ita")
                body["dimensionFilterGroups"] = new[] { new { filters = new[] { new { dimension = "country", @operator = "equals", expression = "ita" } } } };
            var endpoint = $"https://www.googleapis.com/webmasters/v3/sites/{Uri.EscapeDataString(property)}/searchAnalytics/query";
            return (await PostAsync<AnalyticsResponse>(endpoint, body, ct)).Rows ?? [];
        }

        // Property totals cannot be reconstructed by summing pages or disclosed search queries.
        var total = (await Read([])).SingleOrDefault();
        var pages = await Read(["page"]);
        var queries = await Read(["query"]);
        var paths = new Dictionary<string, SearchCounts>();
        foreach (var row in pages)
        {
            if (row.Keys is [string key] && Uri.TryCreate(key, UriKind.Absolute, out var uri)
                && uri.GetLeftPart(UriPartial.Authority) == origin.GetLeftPart(UriPartial.Authority)
                && uri.Query.Length == 0 && uri.Fragment.Length == 0)
                paths[uri.AbsolutePath] = new(row.Clicks, row.Impressions);
        }
        var segments = queries.Where(r => r.Keys is { Length: 1 }).GroupBy(r => Intent(r.Keys![0]))
            .ToDictionary(g => g.Key, g => new SearchCounts(g.Sum(r => r.Clicks), g.Sum(r => r.Impressions)));
        return new SearchWindow(market, start, end, total == null ? null : new(total.Clicks, total.Impressions),
            paths, segments, pages.Length == RowLimit, queries.Length == RowLimit);
    }

    private sealed record AnalyticsResponse(Row[]? Rows);
    private sealed record Row(string[]? Keys,
        [property: System.Text.Json.Serialization.JsonPropertyName("clicks")] decimal RawClicks,
        [property: System.Text.Json.Serialization.JsonPropertyName("impressions")] decimal RawImpressions)
    {
        [System.Text.Json.Serialization.JsonIgnore] public long Clicks => Count(RawClicks);
        [System.Text.Json.Serialization.JsonIgnore] public long Impressions => Count(RawImpressions);
        private static long Count(decimal value) =>
            value >= 0 && value == decimal.Truncate(value) ? decimal.ToInt64(value) : throw new JsonException();
    }
    private sealed record InspectionResponse(InspectionResult? InspectionResult);
    private sealed record InspectionResult(string? InspectionResultLink, IndexStatus? IndexStatusResult);
    private sealed record IndexStatus(string? Verdict, string? CoverageState, string? GoogleCanonical, string? UserCanonical, DateTimeOffset? LastCrawlTime);
}
