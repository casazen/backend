using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Services;
using Casazen.Core.SiteProfile.Contracts;
using Casazen.Core.SiteProfile.Options;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Email;
using Google.Apis.Auth.OAuth2.Responses;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.SiteProfile.Services.SearchConsole;

public sealed class SearchConsoleReport(
    IOptions<SearchConsoleOptions> settings,
    PublicSiteLinks links,
    ISeoContentService content,
    SearchConsoleClient google,
    IFileStorage storage,
    IDataProtectionProvider protection,
    ILogger<SearchConsoleReport> logger,
    TimeProvider? clock = null) : ISearchConsoleReport
{
    private readonly SearchConsoleOptions options = settings.Value;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly IDataProtector protector = protection.CreateProtector("CasaZen.SearchConsole.v1");
    private readonly Uri? origin = Uri.TryCreate(links.TryPublicPage("/"), UriKind.Absolute, out var uri) ? uri : null;

    private string Key => "platform/search-console/" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes($"{origin}|{options.Property}"))) + ".bin";

    private SearchReport Empty(string state) => new(state, null, null, origin?.GetLeftPart(UriPartial.Authority), [], []);

    public async Task<SearchReport> ReadAsync(CancellationToken cancellationToken)
    {
        if (!options.Configured) return Empty("disconnected");
        if (origin == null || !SearchInventory.IsPropertyOf(options.Property!, origin)) return Empty("configuration");
        await using var stream = await storage.OpenReadAsync(StorageBucket.Private, Key, cancellationToken);
        if (stream == null) return Empty("pending");
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return JsonSerializer.Deserialize<SearchReport>(protector.Unprotect(buffer.ToArray())) ?? throw new JsonException();
    }

    private async Task SaveAsync(SearchReport report, CancellationToken ct)
    {
        await using var stream = new MemoryStream(protector.Protect(JsonSerializer.SerializeToUtf8Bytes(report)));
        await storage.PutAsync(StorageBucket.Private, Key, stream, "application/octet-stream", ct);
    }

    public async Task SynchronizeAsync(CancellationToken cancellationToken)
    {
        var before = await ReadAsync(cancellationToken);
        if (before.State is "disconnected" or "configuration" || origin == null) return;
        var now = time.GetUtcNow();
        if (before.AttemptedAt is { } lastAttempt &&
            RomeCalendar.DateInRome(lastAttempt.UtcDateTime) == RomeCalendar.DateInRome(now.UtcDateTime)) return;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMinutes(12));
        var ct = budget.Token;
        SearchReport after;
        try
        {
            var published = await content.GetPublishedPagesAsync(ct);
            var site = await TrySitemapAsync(origin, false, ct);
            var local = await TrySitemapAsync(origin, true, ct);
            var pages = SearchInventory.Reconcile(published, site, local, before.Pages);
            var state = site == null || local == null ? "partial" : "ready";
            var windows = new List<SearchWindow>();
            // Search Console groups web data by Pacific date. Leave the last three days out of both markets.
            var date = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"));
            var end = DateOnly.FromDateTime(date.DateTime).AddDays(-4);
            foreach (string market in new[] { "all", "ita" })
            {
                foreach (var last in new[] { end, end.AddDays(-28) })
                {
                    var window = await google.WindowAsync(origin, last, market, ct);
                    var paths = pages.Select(p => p.Path).ToHashSet(StringComparer.Ordinal);
                    windows.Add(window with { ByPath = window.ByPath.Where(kv => paths.Contains(kv.Key)).ToDictionary() });
                }
            }

            var old = before.Pages.ToDictionary(p => p.Path);
            var changed = pages.Where(p => old.TryGetValue(p.Path, out var previous) &&
                (p.Published != previous.Published || (p.InSitemap.HasValue && previous.InSitemap.HasValue &&
                    p.InSitemap != previous.InSitemap))).Select(p => p.Path).ToHashSet(StringComparer.Ordinal);
            foreach (int i in InspectionQueue(pages, options.DailyInspections, changed))
            {
                var page = pages[i];
                try
                {
                    var result = await google.InspectAsync(new Uri(origin, page.Path).AbsoluteUri, now, ct);
                    pages[i] = page with
                    {
                        Inspection = result,
                        Error = null,
                        LostIndex = result.Status == "unavailable" ? page.LostIndex : result.Status != "indexed" && (page.LostIndex || page.Inspection?.Status == "indexed"),
                    };
                }
                catch (HttpRequestException ex)
                {
                    state = Failure(ex);
                    pages[i] = page with { Error = state };
                    if (state is "permission" or "quota" || ex.StatusCode is null or >= HttpStatusCode.InternalServerError)
                        break;
                }
            }
            after = new SearchReport(state, now, now, before.Origin, pages, windows);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var state = ex switch
            {
                TokenResponseException or CryptographicException or ArgumentException or FormatException => "credentials",
                HttpRequestException request => Failure(request),
                _ => "error",
            };
            // Never log provider payloads, query strings, tokens or exception messages.
            logger.LogWarning("Search Console sync failed ({FailureType}, {Status})", ex.GetType().Name, state);
            after = before with { State = state, AttemptedAt = now };
        }
        await SaveAsync(after, cancellationToken);
    }

    public static IEnumerable<int> InspectionQueue(SearchPage[] pages, int limit, HashSet<string>? changed = null) =>
        Enumerable.Range(0, pages.Length)
            .OrderByDescending(i => changed?.Contains(pages[i].Path) == true)
            .ThenBy(i => pages[i].Inspection?.CheckedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(i => pages[i].Group == "product")
            .ThenBy(i => pages[i].Path, StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 1, 500));

    private static string Failure(HttpRequestException ex) => ex.StatusCode switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "permission",
        HttpStatusCode.TooManyRequests => "quota",
        _ => "partial",
    };

    private async Task<HashSet<string>?> TrySitemapAsync(Uri source, bool editorial, CancellationToken ct)
    {
        try
        {
            return await google.SitemapAsync(source, editorial, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or InvalidDataException or System.Xml.XmlException or TaskCanceledException)
        {
            logger.LogWarning("Cannot read sitemap ({Editorial}, {FailureType})", editorial, ex.GetType().Name);
            return null;
        }
    }
}
