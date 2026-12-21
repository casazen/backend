using Casazen.Core.SiteProfile.Options;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.SiteProfile.Services.SearchConsole;

public interface ISearchConsoleAccess
{
    Task<string> GetTokenAsync(CancellationToken ct);
}

// No credentials are loaded when reading the dashboard. Rotation takes effect on the next service restart.
public sealed class SearchConsoleAccess(IOptions<SearchConsoleOptions> settings) : ISearchConsoleAccess
{
    private readonly Lazy<ServiceAccountCredential> credential = new(() =>
        new ServiceAccountCredential(new ServiceAccountCredential.Initializer(settings.Value.ClientEmail!)
        {
            Scopes = ["https://www.googleapis.com/auth/webmasters.readonly"],
            UseJwtAccessWithScopes = false,
        }.FromPrivateKey(settings.Value.PrivateKey!.Replace("\\n", "\n"))));

    public Task<string> GetTokenAsync(CancellationToken ct) =>
        credential.Value.GetAccessTokenForRequestAsync(null, ct);
}
