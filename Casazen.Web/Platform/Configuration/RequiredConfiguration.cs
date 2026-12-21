using Casazen.Core.Utilities;

namespace Casazen.Web.Configuration;

/// <summary>
/// Settings the API cannot run without (FD-12, A9-19). Outside Development and Testing (Production, Staging, …) a
/// missing value stops the startup with an explicit message, like the email (FD-13), the Hangfire schema (FD-11) and
/// the storage (FD-07) settings. Optional integrations (Stripe, Auth0 Management API) never block the startup:
/// <c>/api/health/ready</c> reports them as <c>degraded</c>. Variables: <c>docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura</c>.
/// </summary>
public static class RequiredConfiguration
{
    public const string ConnectionStringVariable = "ConnectionStrings__DefaultConnection";

    public static bool IsEnforced(IHostEnvironment environment) =>
        !environment.IsDevelopment() && !environment.IsEnvironment("Testing");

    public static bool IsMissing(string? value) => ConfigurationPlaceholder.IsMissing(value);

    public static void EnsureDatabaseConnection(string? connectionString, IHostEnvironment environment)
    {
        if (!IsEnforced(environment) || !string.IsNullOrWhiteSpace(connectionString))
            return;

        throw new InvalidOperationException(
            $"{ConnectionStringVariable} is missing (environment {environment.EnvironmentName}): the API would keep its " +
            "data in memory and run no background job. Set the Supabase connection string of this environment, " +
            "see docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura.");
    }
}
