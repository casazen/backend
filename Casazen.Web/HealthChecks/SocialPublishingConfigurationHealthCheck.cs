using Casazen.Core.Features;
using Casazen.Core.Options;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Casazen.Web.HealthChecks;

// Configuration only, no call to the provider. Social publishing is optional: anything missing is degraded, never a failed startup, and the
// description names variables, never values.
public sealed class SocialPublishingConfigurationHealthCheck(
    IFeatureFlags flags,
    IOptions<SocialOptions> social,
    IOptions<MetaSocialOptions> meta,
    IOptions<SocialPublishingOptions> ayrshare) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            return Task.FromResult(Check());
        }
        catch (Exception e)
        {
            return Task.FromResult(HealthCheckResult.Degraded($"Social publishing configuration could not be read ({e.GetType().Name})."));
        }
    }

    private HealthCheckResult Check()
    {
        if (!flags.IsEnabled(FeatureFlags.MarketingSocialPublishing)) return HealthCheckResult.Healthy("Social publishing off.");
        var provider = social.Value.Provider?.Trim().ToLowerInvariant();
        if (provider == SocialOptions.Meta)
        {
            var problems = meta.Value.Problems();
            return problems.Count == 0
                ? HealthCheckResult.Healthy($"Social publishing through Meta Graph {meta.Value.ApiVersion}.")
                : HealthCheckResult.Degraded("Social publishing (Meta) not configured: missing or invalid " + string.Join(", ", problems) + ".");
        }

        if (provider == SocialOptions.Ayrshare)
            return ayrshare.Value.IsConfigured
                ? HealthCheckResult.Healthy("Social publishing through Ayrshare.")
                : HealthCheckResult.Degraded("Social publishing (Ayrshare) not configured: missing Social__Ayrshare__ApiKey.");

        return HealthCheckResult.Degraded("Social__Provider must be meta or ayrshare.");
    }
}
