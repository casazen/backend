using Casazen.Web.Extensions;

namespace Casazen.Web.Infrastructure;

/// <summary>
/// Whether a visit through a promotional link counts: at most one per asset and client (the IPv4 address, or the /64 prefix of an IPv6 one)
/// in a fixed 30-minute window, so a refresh, a second click or a reopened e-mail is one visit. It never refuses a request: the visitor is
/// always redirected. Counters live in memory, per replica, and the key is a hash: no address is stored.
/// </summary>
/// <remarks>Configuration: <c>RateLimiting:MarketingVisitCount:PermitLimit</c> and <c>WindowSeconds</c>.</remarks>
public sealed class MarketingVisitCountLimiter(IConfiguration configuration) : PerEmailRateLimiter(Policy, configuration)
{
    public static RateLimitPolicyDefinition Policy { get; } = new("MarketingVisitCount", 1, TimeSpan.FromMinutes(30));

    public bool Counts(Guid assetId, string clientKey) => TryAcquire(assetId.ToString("N"), clientKey, out _);
}
