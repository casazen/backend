using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Casazen.Core.SiteProfile.Options;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.SiteProfile.Services.SearchConsole;

public interface ISearchConsoleAccess
{
    Task<string> GetTokenAsync(CancellationToken ct);
}

// No credentials are loaded when reading the dashboard. Rotation takes effect on the next service restart.
public sealed class SearchConsoleAccess(IOptions<SearchConsoleOptions> settings, IHttpClientFactory clients) : ISearchConsoleAccess, IDisposable
{
    private readonly Lazy<ServiceAccountCredential> credential = new(() =>
        new ServiceAccountCredential(new ServiceAccountCredential.Initializer(settings.Value.ClientEmail!)
        {
            Scopes = [ReadOnlyScope],
            UseJwtAccessWithScopes = false,
        }.FromPrivateKey(settings.Value.PrivateKey!.Replace("\\n", "\n"))));

    private const string ReadOnlyScope = "https://www.googleapis.com/auth/webmasters.readonly";
    private readonly SemaphoreSlim refresh = new(1, 1);
    private string? cached;
    private DateTimeOffset expires;

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var config = settings.Value;
        if (!config.Configured) throw new InvalidOperationException("Incomplete Search Console configuration.");
        if (!config.UsesOAuth) return await credential.Value.GetAccessTokenForRequestAsync(null, ct);

        await refresh.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (cached != null && expires > now) return cached;
            using var client = clients.CreateClient(nameof(SearchConsoleAccess));
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = config.OAuthClientId!,
                ["client_secret"] = config.OAuthClientSecret!,
                ["refresh_token"] = config.OAuthRefreshToken!,
                ["grant_type"] = "refresh_token",
            });
            using var response = await client.PostAsync("https://oauth2.googleapis.com/token", form, ct);
            response.EnsureSuccessStatusCode();
            var token = await response.Content.ReadFromJsonAsync<Token>(ct);
            if (token?.Scope != ReadOnlyScope || token.Type != "Bearer" || token.Seconds <= 60
                || string.IsNullOrWhiteSpace(token.Value))
                throw new InvalidOperationException("Expected a read-only Search Console access token.");
            expires = now.AddSeconds(Math.Min(token.Seconds, 3600) - 60);
            return cached = token.Value;
        }
        finally
        {
            refresh.Release();
        }
    }

    public void Dispose() => refresh.Dispose();

    private sealed record Token(
        [property: JsonPropertyName("access_token")] string? Value,
        [property: JsonPropertyName("token_type")] string? Type,
        [property: JsonPropertyName("expires_in")] int Seconds,
        string? Scope);
}
