using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.External.Meta;

public sealed record MetaPageCandidate(string Id, string Name, string? Link, string? InstagramId, string? InstagramUsername);

public sealed record MetaPendingPublish(Guid AssetId, IReadOnlyList<string> Platforms, DateTime? ScheduledAt, string? ReturnPath);

// Facebook Login for Business with a user-token configuration: the code becomes a long-lived user token on the server, and the token of the chosen
// Page, taken from it, does not expire. Only the Page token is kept, encrypted, on the org's connection; the user token lives in the link session
// until the Page is chosen. The state is bound to the org, the person and the redirect URI and works once. Codes, states and tokens are never
// logged.
public sealed class MetaSocialConnector(AppDbContext db, MetaGraphClient graph, IOptions<MetaSocialOptions> options, TimeProvider clock,
    ILogger<MetaSocialConnector> logger)
{
    public static readonly string[] FacebookScopes = ["pages_show_list", "pages_read_engagement", "pages_manage_posts"];
    public static readonly string[] InstagramScopes = ["instagram_basic", "instagram_content_publish"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PickLifetime = TimeSpan.FromMinutes(30);

    private MetaSocialOptions Settings => options.Value;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private sealed class Candidates
    {
        public string Scopes { get; set; } = "";
        public List<MetaPageCandidate> Pages { get; set; } = [];
    }

    public static DomainRuleException Invalid(string code) => new(code, code);

    public async Task<string> StartAsync(HostScope scope, string userId, MetaPendingPublish? pending, bool reconnect, CancellationToken ct)
    {
        if (!Settings.IsConfigured) throw Invalid("marketing_social_unavailable");
        var now = Now;
        await db.MarketingSocialLinkSessions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(s => s.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        await db.MarketingSocialLinkSessions.Where(s => s.OrgId == scope.OrgId && s.UserId == userId).ExecuteDeleteAsync(ct);

        var state = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        db.MarketingSocialLinkSessions.Add(new MarketingSocialLinkSession
        {
            OrgId = scope.OrgId,
            UserId = userId,
            Provider = SocialOptions.Meta,
            StateHash = Hash(state),
            RedirectUri = Settings.RedirectUri,
            ExpiresAt = now + StateLifetime,
            CreatedAt = now,
            PendingAssetId = pending?.AssetId,
            PendingPlatforms = pending is null ? null : string.Join(',', pending.Platforms),
            PendingScheduledAt = pending?.ScheduledAt,
            ReturnPath = pending?.ReturnPath,
        });
        await db.SaveChangesAsync(ct);

        var query = new Dictionary<string, string?>
        {
            ["client_id"] = Settings.AppId.Trim(),
            ["redirect_uri"] = Settings.RedirectUri,
            ["state"] = state,
            ["response_type"] = "code",
        };
        if (!string.IsNullOrWhiteSpace(Settings.ConfigId)) query["config_id"] = Settings.ConfigId.Trim();
        else query["scope"] = Settings.Scopes.Trim();
        // A first connection asks Facebook to confirm the person, so a browser already signed in to another account does not link the wrong
        // Pages; a reconnect keeps the known account and only asks again for the permissions that were declined or revoked.
        query["auth_type"] = reconnect ? "rerequest" : "reauthenticate";
        return QueryHelpers.AddQueryString($"https://www.facebook.com/{Settings.ApiVersion}/dialog/oauth", query);
    }

    // One refusal for an unknown, used or expired state, or one of another org or person: nothing tells them apart.
    public async Task<MarketingSocialLinkSession> CompleteAsync(HostScope scope, string userId, string code, string state, CancellationToken ct)
    {
        if (!Settings.IsConfigured) throw Invalid("marketing_social_unavailable");
        if (string.IsNullOrWhiteSpace(code) || code.Length > 1024 || string.IsNullOrWhiteSpace(state) || state.Length > 128)
            throw Invalid("marketing_social_link_invalid");
        var hash = Hash(state.Trim());
        var now = Now;
        var redirect = Settings.RedirectUri;
        var consumed = await db.MarketingSocialLinkSessions
            .Where(s => s.StateHash == hash && s.OrgId == scope.OrgId && s.UserId == userId && s.RedirectUri == redirect && s.ExpiresAt > now &&
                        s.UserToken == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.StateHash, (string?)null), ct);
        if (consumed != 1) throw Invalid("marketing_social_link_invalid");
        var session = await db.MarketingSocialLinkSessions.SingleAsync(s => s.OrgId == scope.OrgId && s.UserId == userId, ct);

        try
        {
            var shortLived = await graph.ExchangeCodeAsync(code.Trim(), ct);
            if (!shortLived.Ok || shortLived.Text("access_token") is not { } shortToken) throw Invalid("marketing_social_link_failed");
            var scopes = await CheckUserTokenAsync(shortToken, ct);
            var longLived = await graph.LongLivedAsync(shortToken, ct);
            if (!longLived.Ok || longLived.Text("access_token") is not { } userToken) throw Invalid("marketing_social_link_failed");
            var me = await graph.GetAsync("me", "me", new Dictionary<string, string?> { ["fields"] = "id" }, userToken, ct);
            if (!me.Ok || me.Text("id") is not { } externalUserId) throw Invalid("marketing_social_link_failed");
            var pages = await PagesAsync(userToken, ct);
            if (pages.Count == 0) throw Invalid("marketing_social_no_pages");

            session.UserToken = userToken;
            session.ExternalUserId = externalUserId;
            session.CandidatesJson = JsonSerializer.Serialize(new Candidates { Scopes = string.Join(',', scopes), Pages = pages }, Json);
            session.ExpiresAt = now + PickLifetime;
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Meta link of org {OrgId}: authorization received, {Pages} Page(s) to choose from", scope.OrgId, pages.Count);
            return session;
        }
        catch (DomainRuleException)
        {
            db.MarketingSocialLinkSessions.Remove(session);
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<MarketingSocialLinkSession?> SessionAsync(HostScope scope, string userId, CancellationToken ct)
    {
        var now = Now;
        return await db.MarketingSocialLinkSessions.SingleOrDefaultAsync(s => s.OrgId == scope.OrgId && s.UserId == userId && s.ExpiresAt > now, ct);
    }

    public static IReadOnlyList<MetaPageCandidate> CandidatesOf(MarketingSocialLinkSession session) => Read(session).Pages;

    public async Task<MarketingSocialConnection> SelectAsync(HostScope scope, string userId, MarketingSocialLinkSession session, string pageId,
        CancellationToken ct)
    {
        if (session.UserToken is not { } userToken || session.CompletedAt is not null || session.ExpiresAt <= Now)
            throw Invalid("marketing_social_link_expired");
        var candidates = Read(session);
        if (candidates.Pages.All(p => p.Id != pageId)) throw Invalid("marketing_social_page_not_allowed");

        var page = await graph.GetAsync("{page}", pageId, new Dictionary<string, string?>
        {
            ["fields"] = "id,name,link,access_token,instagram_business_account{id,username,name}",
        }, userToken, ct);
        if (!page.Ok || page.Text("access_token") is not { } pageToken) throw Invalid("marketing_social_link_failed");
        var check = await graph.DebugTokenAsync(pageToken, ct);
        var data = check.Ok && check.Body.TryGetProperty("data", out var d) ? d : default;
        if (data.ValueKind != JsonValueKind.Object || !Flag(data, "is_valid") || Text(data, "app_id") != Settings.AppId.Trim() ||
            !string.Equals(Text(data, "type"), "PAGE", StringComparison.OrdinalIgnoreCase) ||
            Text(data, "profile_id") is { } profile && profile != pageId)
            throw Invalid("marketing_social_link_failed");
        DateTime? expiresAt = data.TryGetProperty("expires_at", out var expires) && expires.TryGetInt64(out var seconds) && seconds > 0
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : null;
        if (expiresAt is not null)
            logger.LogWarning("Meta link of org {OrgId}: the Page token expires on {ExpiresAt}; a reconnection will be asked before", scope.OrgId, expiresAt);

        var instagramAllowed = InstagramScopes.All(s => candidates.Scopes.Split(',').Contains(s));
        var accounts = MetaSocialPublisher.AccountsOf(page.Body).Where(a => instagramAllowed || a.Platform != MetaSocialPublisher.Instagram).ToList();
        var now = Now;
        var connection = await db.MarketingSocialConnections.SingleOrDefaultAsync(c => c.OrgId == scope.OrgId, ct);
        if (connection is null)
        {
            connection = new MarketingSocialConnection { OrgId = scope.OrgId, CreatedAt = now };
            db.MarketingSocialConnections.Add(connection);
        }

        connection.Provider = SocialOptions.Meta;
        connection.ProfileKey = pageToken;
        connection.ProviderRef = pageId;
        connection.InstagramAccountId = accounts.FirstOrDefault(a => a.Platform == MetaSocialPublisher.Instagram)?.ExternalId;
        connection.ExternalUserId = session.ExternalUserId;
        connection.Scopes = candidates.Scopes.Length > 500 ? candidates.Scopes[..500] : candidates.Scopes;
        connection.TokenExpiresAt = expiresAt;
        connection.ReconnectRequiredAt = null;
        connection.LastError = null;
        connection.ConnectedBy = userId.Length > 128 ? userId[..128] : userId;
        connection.CheckedAt = now;
        connection.AccountsJson = JsonSerializer.Serialize(accounts, Json);

        session.UserToken = null;
        session.CandidatesJson = "[]";
        session.CompletedAt = now;
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Meta link of org {OrgId}: Page chosen (Instagram linked: {Instagram})", scope.OrgId, connection.InstagramAccountId is not null);
        return connection;
    }

    // Best effort: the row is deleted whatever Meta answers. The permissions are revoked only when no other org was connected by the same person.
    public async Task RevokeAsync(MarketingSocialConnection connection, CancellationToken ct)
    {
        if (!Settings.IsConfigured || connection.Provider != SocialOptions.Meta || connection.ExternalUserId is not { } person) return;
        var shared = await db.MarketingSocialConnections.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AnyAsync(c => c.ExternalUserId == person && c.OrgId != connection.OrgId, ct);
        if (shared) return;
        var response = await graph.DeleteAsync("{user}/permissions", $"{person}/permissions", graph.AppToken, ct);
        if (!response.Ok) logger.LogWarning("Meta permissions of the disconnected org {OrgId} not revoked; the connection is deleted anyway", connection.OrgId);
    }

    private async Task<IReadOnlyList<string>> CheckUserTokenAsync(string token, CancellationToken ct)
    {
        var check = await graph.DebugTokenAsync(token, ct);
        var data = check.Ok && check.Body.TryGetProperty("data", out var d) ? d : default;
        if (data.ValueKind != JsonValueKind.Object || !Flag(data, "is_valid") || Text(data, "app_id") != Settings.AppId.Trim() ||
            !string.Equals(Text(data, "type"), "USER", StringComparison.OrdinalIgnoreCase))
            throw Invalid("marketing_social_link_failed");
        var scopes = data.TryGetProperty("scopes", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!).ToList()
            : [];
        if (!FacebookScopes.All(scopes.Contains)) throw Invalid("marketing_social_permissions_missing");
        return scopes;
    }

    private async Task<List<MetaPageCandidate>> PagesAsync(string userToken, CancellationToken ct)
    {
        var pages = new List<MetaPageCandidate>();
        string? after = null;
        for (var round = 0; round < 5; round++)
        {
            var response = await graph.GetAsync("me/accounts", "me/accounts", new Dictionary<string, string?>
            {
                ["fields"] = "id,name,link,tasks,instagram_business_account{id,username,name}",
                ["limit"] = "100",
                ["after"] = after,
            }, userToken, ct);
            if (!response.Ok) throw Invalid("marketing_social_link_failed");
            if (response.Body.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var page in data.EnumerateArray())
                {
                    var tasks = page.TryGetProperty("tasks", out var t) && t.ValueKind == JsonValueKind.Array
                        ? t.EnumerateArray().Select(x => x.GetString()).ToList() : [];
                    if (!tasks.Contains("CREATE_CONTENT") && !tasks.Contains("MANAGE")) continue;
                    if (Text(page, "id") is not { } id) continue;
                    var ig = page.TryGetProperty("instagram_business_account", out var i) && i.ValueKind == JsonValueKind.Object ? i : default;
                    pages.Add(new MetaPageCandidate(id, Text(page, "name") ?? id, Text(page, "link"),
                        ig.ValueKind == JsonValueKind.Object ? Text(ig, "id") : null, ig.ValueKind == JsonValueKind.Object ? Text(ig, "username") : null));
                }
            }

            after = response.Body.TryGetProperty("paging", out var paging) && paging.TryGetProperty("next", out _) &&
                    paging.TryGetProperty("cursors", out var cursors) ? Text(cursors, "after") : null;
            if (after is null) break;
        }

        // A Page with its Instagram account first: it is the one most hosts want, and the picker preselects it.
        return pages.DistinctBy(p => p.Id).OrderByDescending(p => p.InstagramId is not null).ToList();
    }

    private static Candidates Read(MarketingSocialLinkSession session)
    {
        try
        {
            return session.CandidatesJson.TrimStart().StartsWith('{')
                ? JsonSerializer.Deserialize<Candidates>(session.CandidatesJson, Json) ?? new Candidates()
                : new Candidates();
        }
        catch (JsonException)
        {
            return new Candidates();
        }
    }

    private static string Hash(string state) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(state)));

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? value.ToString() : null;
}
