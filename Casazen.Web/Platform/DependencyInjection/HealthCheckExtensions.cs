using Casazen.Web.Configuration;
using Casazen.Web.HealthChecks;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Casazen.Web.Extensions;

/// <summary>
/// Real health checks (FD-12, A9-19, issue #16), all anonymous:
/// <list type="bullet">
///   <item><c>/api/health/live</c>: the process answers; no dependency is checked;</item>
///   <item><c>/api/health/ready</c>: database, Hangfire, the connection budget of the database (db-connections), the ISTAT comuni list and configuration of email, storage, Stripe, Auth0, the Vercel
///   Domains API (custom domains, BK-17), the public API URL (iCal links), the publication of the legal documents (LEGAL-TEXTS, DEPLOY-CFG) and the model
///   files of the identity verification (<c>biometrics</c>, never unhealthy: the operator path keeps working); 200 when
///   healthy or degraded (an optional integration is missing), 503 when unhealthy;</item>
///   <item><c>/api/health</c>: same as ready (kept for CI and the existing smoke scripts).</item>
/// </list>
/// Every body carries the commit of the build (<see cref="BuildInfo"/>) so CI can check which deployment answered.
/// Context: <c>docs/documentazione-tecnica.md#18-collaudo-rilascio-e-operatività</c>.
/// </summary>
public static class HealthCheckExtensions
{
    public const string ReadyTag = "ready";

    public const string LivePath = "/api/health/live";
    public const string ReadyPath = "/api/health/ready";
    public const string LegacyPath = "/api/health";

    public static readonly TimeSpan DependencyTimeout = TimeSpan.FromSeconds(5);

    public static IServiceCollection AddCasazenHealthChecks(this IServiceCollection services)
    {
        services.AddSingleton(sp => BuildInfo.FromConfiguration(sp.GetRequiredService<IConfiguration>()));

        services.AddHealthChecks()
            .AddCheck<DatabaseHealthCheck>("database", tags: [ReadyTag], timeout: DependencyTimeout)
            .AddCheck<HangfireHealthCheck>("hangfire", tags: [ReadyTag], timeout: DependencyTimeout)
            .AddCheck<DatabaseConnectionsHealthCheck>("db-connections", tags: [ReadyTag])
            .AddCheck<EmailConfigurationHealthCheck>("email", tags: [ReadyTag])
            .AddCheck<StorageConfigurationHealthCheck>("storage", tags: [ReadyTag])
            .AddCheck<StripeConfigurationHealthCheck>("stripe", tags: [ReadyTag])
            .AddCheck<EInvoicingConfigurationHealthCheck>("einvoicing", failureStatus: HealthStatus.Degraded, tags: [ReadyTag], timeout: DependencyTimeout)
            // E22/F01/US01/T01: the models of the identity verification. Non-blocking by construction: an exception of the check itself is
            // degraded too, never unhealthy, because without the models the operator path keeps working.
            .AddCheck<BiometricsHealthCheck>("biometrics", failureStatus: HealthStatus.Degraded, tags: [ReadyTag])
            .AddCheck<Auth0ConfigurationHealthCheck>("auth0", tags: [ReadyTag])
            .AddCheck<VercelDomainsConfigurationHealthCheck>("vercel", tags: [ReadyTag])
            .AddCheck<ApiBaseUrlHealthCheck>("api-url", tags: [ReadyTag])
            .AddCheck<LegalDocumentsHealthCheck>("legal", tags: [ReadyTag])
            .AddCheck<SocialPublishingConfigurationHealthCheck>("social", failureStatus: HealthStatus.Degraded, tags: [ReadyTag])
            .AddCheck<ComuniDatasetHealthCheck>("comuni", tags: [ReadyTag], timeout: DependencyTimeout);

        return services;
    }

    public static IEndpointRouteBuilder MapCasazenHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapHealthChecks(LivePath, new HealthCheckOptions
        {
            Predicate = _ => false,
            ResponseWriter = HealthResponseWriter.WriteAsync,
        }).AllowAnonymous();

        var ready = new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains(ReadyTag),
            ResponseWriter = HealthResponseWriter.WriteAsync,
        };
        endpoints.MapHealthChecks(ReadyPath, ready).AllowAnonymous();
        endpoints.MapHealthChecks(LegacyPath, ready).AllowAnonymous();

        return endpoints;
    }
}
