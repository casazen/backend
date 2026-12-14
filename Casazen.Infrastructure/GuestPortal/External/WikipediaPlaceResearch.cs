using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Services;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.External;

public sealed partial class WikipediaPlaceResearch(IHttpClientFactory httpClientFactory, ILogger<WikipediaPlaceResearch> logger) : IPublicPlaceResearch
{
    public const string HttpClientName = "PlaceResearch";
    public const string UserAgent = "Mozilla/5.0 (compatible; place-research)";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    private const string Api = "https://it.wikipedia.org/w/api.php";
    private const string SightsLabel = "Da vedere e da fare: ";
    private const int Candidates = 8;
    private const int MaxSources = 4;
    private const int SourceChars = 1200;
    private const int PrimaryChars = 2400;
    private const int EventChars = 3000;

    private static readonly string[] SightHeadings =
    [
        "monument", "interesse", "vedere", "attrazion", "muse", "architett", "natura", "parch", "spiagg",
        "escursion", "manifestaz", "event", "tradizion", "gastronom", "sport", "turism", "cultur",
    ];

    private static readonly string[] EventHeadings =
    [
        "manifestaz", "event", "fest", "sagr", "palio", "fier", "tradizion", "folclor", "folklor", "carneval", "ricorrenz",
    ];

    public async Task<IReadOnlyList<PlaceSource>> FindEventsAsync(string place, CancellationToken cancellationToken = default)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(Timeout);
            return await EventsResearchAsync(httpClientFactory.CreateClient(HttpClientName), place, deadline.Token);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException ||
                                  (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning("Public event research unavailable ({ErrorType})", e.GetType().Name);
            return [];
        }
    }

    public async Task<IReadOnlyList<PlaceSource>> FindAsync(string place, string? country, CancellationToken cancellationToken = default)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(Timeout);
            return await ResearchAsync(httpClientFactory.CreateClient(HttpClientName), place, country, deadline.Token);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException ||
                                  (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning("Public place research unavailable ({ErrorType})", e.GetType().Name);
            return [];
        }
    }

    private async Task<IReadOnlyList<PlaceSource>> ResearchAsync(HttpClient client, string place, string? country, CancellationToken ct)
    {
        var query = country is null ? place : $"{place} {country}";
        using var search = await GetAsync(client, $"{Api}?action=query&list=search&srsearch={Uri.EscapeDataString(query)}&srlimit={Candidates}&format=json&formatversion=2", ct);
        var titles = Hits(search.RootElement, place);
        if (titles.Count == 0)
            return [];

        using var intros = await GetAsync(client,
            $"{Api}?action=query&prop=extracts|coordinates&exintro=1&explaintext=1&redirects=1&titles={Uri.EscapeDataString(string.Join('|', titles))}&format=json&formatversion=2", ct);
        var pages = Pages(intros.RootElement)
            .Where(page => page.HasCoordinates || IsPlace(page.Title, place))
            .OrderBy(page => IsPlace(page.Title, place) ? 0 : 1)
            .ThenBy(page => RankOf(titles, page.Title))
            .Take(MaxSources)
            .ToList();

        var sources = new List<PlaceSource>();
        foreach (var page in pages)
        {
            var extract = Truncate(page.Extract, SourceChars);
            if (IsPlace(page.Title, place) && await SightsAsync(client, page.Title, ct) is { } sights)
                extract = $"{extract}\n{SightsLabel}{Truncate(sights, Math.Max(PrimaryChars - extract.Length - SightsLabel.Length, 0))}";

            sources.Add(new PlaceSource(page.Title, $"https://it.wikipedia.org/wiki/{Uri.EscapeDataString(page.Title.Replace(' ', '_'))}", extract));
        }

        return sources;
    }

    private static async Task<IReadOnlyList<PlaceSource>> EventsResearchAsync(HttpClient client, string place, CancellationToken ct)
    {
        using var search = await GetAsync(client, $"{Api}?action=query&list=search&srsearch={Uri.EscapeDataString(place)}&srlimit={Candidates}&format=json&formatversion=2", ct);
        if (Hits(search.RootElement, place).FirstOrDefault(title => IsPlace(title, place)) is not { } title)
            return [];

        using var article = await GetAsync(client,
            $"{Api}?action=query&prop=extracts&explaintext=1&redirects=1&titles={Uri.EscapeDataString(title)}&format=json&formatversion=2", ct);
        if (Pages(article.RootElement).FirstOrDefault() is not { } page || EventsOf(page.Extract) is not { } events)
            return [];

        return [new PlaceSource(page.Title, $"https://it.wikipedia.org/wiki/{Uri.EscapeDataString(page.Title.Replace(' ', '_'))}", Truncate(events, EventChars))];
    }

    // Events are often a subsection ("=== Eventi ===" under "== Cultura =="), and the names of the single events are
    // the headings below it, so every level counts and a matching section keeps its subsections with their titles.
    internal static string? EventsOf(string article)
    {
        var text = new StringBuilder();
        int? inside = null;
        foreach (var raw in article.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith("==", StringComparison.Ordinal))
            {
                var level = line.TakeWhile(c => c == '=').Count();
                var heading = line.Trim('=', ' ');
                if (inside is { } open && level <= open)
                    inside = null;
                if (inside is null && EventHeadings.Any(word => heading.Contains(word, StringComparison.OrdinalIgnoreCase)))
                    inside = level;
                else if (inside is not null)
                    text.Append(heading).Append(": ");
                continue;
            }

            if (inside is not null)
                text.Append(line.TrimEnd(';', '.', ',')).Append("; ");
        }

        var events = text.ToString().TrimEnd(' ', ';', ':');
        return events.Length == 0 ? null : events;
    }

    private async Task<string?> SightsAsync(HttpClient client, string title, CancellationToken ct)
    {
        try
        {
            using var article = await GetAsync(client,
                $"{Api}?action=query&prop=extracts&explaintext=1&redirects=1&titles={Uri.EscapeDataString(title)}&format=json&formatversion=2", ct);
            return Pages(article.RootElement).FirstOrDefault() is { } page ? SightsOf(page.Extract) : null;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException)
        {
            logger.LogWarning("Public place research could not read the sights ({ErrorType})", e.GetType().Name);
            return null;
        }
    }

    private static string? SightsOf(string article)
    {
        var sections = new List<(string Heading, StringBuilder Body)>();
        foreach (var raw in article.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith("==", StringComparison.Ordinal))
            {
                if (!line.StartsWith("===", StringComparison.Ordinal))
                    sections.Add((line.Trim('=', ' '), new StringBuilder()));
                continue;
            }

            if (sections.Count > 0)
                sections[^1].Body.Append(line.TrimEnd(';', '.', ',')).Append("; ");
        }

        var picked = sections
            .Select(section => (section.Body, Rank: Array.FindIndex(SightHeadings, word => section.Heading.Contains(word, StringComparison.OrdinalIgnoreCase))))
            .Where(section => section.Rank >= 0 && section.Body.Length > 0)
            .OrderBy(section => section.Rank)
            .Select(section => section.Body.ToString());
        var text = string.Concat(picked).TrimEnd(' ', ';');
        return text.Length == 0 ? null : text;
    }

    private static List<string> Hits(JsonElement root, string place)
    {
        var titles = new List<string>();
        if (!root.TryGetProperty("query", out var query) || !query.TryGetProperty("search", out var hits) || hits.ValueKind != JsonValueKind.Array)
            return titles;

        foreach (var hit in hits.EnumerateArray())
        {
            var title = Text(hit, "title");
            if (title is null || title.EndsWith("(disambigua)", StringComparison.OrdinalIgnoreCase))
                continue;

            var snippet = WebUtility.HtmlDecode(HtmlTag().Replace(Text(hit, "snippet") ?? string.Empty, string.Empty));
            if (title.Contains(place, StringComparison.OrdinalIgnoreCase) || snippet.Contains(place, StringComparison.OrdinalIgnoreCase))
                titles.Add(title);
        }

        return titles;
    }

    private static List<Page> Pages(JsonElement root)
    {
        var pages = new List<Page>();
        if (!root.TryGetProperty("query", out var query) || !query.TryGetProperty("pages", out var items) || items.ValueKind != JsonValueKind.Array)
            return pages;

        foreach (var item in items.EnumerateArray())
        {
            var title = Text(item, "title");
            var extract = Text(item, "extract")?.Trim();
            if (title is not null && !string.IsNullOrEmpty(extract) && !item.TryGetProperty("missing", out _))
                pages.Add(new Page(title, extract, item.TryGetProperty("coordinates", out _)));
        }

        return pages;
    }

    private static async Task<JsonDocument> GetAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsPlace(string title, string place) => title.Equals(place, StringComparison.OrdinalIgnoreCase);

    private static int RankOf(List<string> titles, string title)
    {
        var index = titles.IndexOf(title);
        return index < 0 ? int.MaxValue : index;
    }

    private static string Truncate(string text, int max)
    {
        if (text.Length <= max)
            return text;

        var cut = text[..max];
        var boundary = cut.LastIndexOfAny(['.', ';', ' ']);
        return (boundary > max / 2 ? cut[..boundary] : cut).TrimEnd(' ', ';', ',');
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTag();

    private sealed record Page(string Title, string Extract, bool HasCoordinates);
}
