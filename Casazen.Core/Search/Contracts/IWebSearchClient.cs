namespace Casazen.Core.Services;

public interface IWebSearchClient
{
    Task<string?> SearchAsync(string query, CancellationToken cancellationToken = default);

    // SearchAsync answers null both when no search provider is configured and when the configured one failed: only the
    // second is a passing condition, whose degraded result is not worth keeping.
    Task<bool> IsConfiguredAsync(CancellationToken cancellationToken = default);
}
