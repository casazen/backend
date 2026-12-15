using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Casazen.Web.HealthChecks;

public static class HealthGuidanceContext
{
    public static string? For(string name, HealthReportEntry entry)
    {
        if (entry.Status is not (HealthStatus.Degraded or HealthStatus.Unhealthy))
            return null;

        // Descriptions can contain configuration values, provider names or exception text.
        // Only fixed guidance selected by known signals and billing booleans reaches the model.
        var description = entry.Description ?? string.Empty;
        if (name == "einvoicing" && description == "Complete invoice setup in staff settings.")
            return PlatformInvoicing(entry.Data);

        var checks = name switch
        {
            "database" => Guidance(description, "Check PostgreSQL availability and schema compatibility with the deployed API.",
                ("No database configured", "No persistent database is configured. Check the environment's database connection setting."),
                ("In-memory database", "In-memory data is temporary. Confirm this is an intentional local or test setup."),
                ("Database unreachable", "The API cannot reach PostgreSQL. Verify service availability and network access from the API."),
                ("EF migration(s) not applied", "The schema is behind the API. Review the release migration logs and target schema with the database team.")),
            "hangfire" => Guidance(description, "Check Hangfire storage and worker heartbeats. Queued work may be delayed.",
                ("Hangfire is not configured", "Background jobs cannot run. Check the database configuration and Hangfire registration."),
                ("Hangfire storage unreachable", "Check database reachability and access to the environment's Hangfire schema."),
                ("only by other instances", "Other instances are processing jobs. Check this instance's worker heartbeat and startup logs."),
                ("No Hangfire server is running", "No worker is processing queued or recurring jobs. Check worker startup logs and database access.")),
            "db-connections" => Guidance(description, "Review the API and Hangfire pool settings against the PostgreSQL connection limit.",
                ("transaction pooler", "PostgreSQL and Hangfire locks need persistent sessions. Verify the session or direct endpoint with the database team."),
                ("The Hangfire connection pool", "The job pool is too small for the worker count. Review worker concurrency and pool capacity together."),
                ("The API may open", "The combined API and Hangfire pools can exceed the server allowance. Compare their limits with the provider's budget."),
                ("The API may use all", "The pools leave no spare connections. Account for deployment overlap and maintenance capacity."),
                ("must not exceed", "Check that the minimum pool size fits within its maximum."),
                ("must be a whole number", "Verify integer ranges for the worker count, pool sizes and connection budget.")),
            "email" => Guidance(description, "Check Resend delivery configuration and the public links used in emails.",
                ("Email__Provider", "Check that the transactional provider is Resend."),
                ("Email__ApiKey", "Verify that the transactional Resend credential is configured for this environment."),
                ("Email__FromAddress", "Check the sender address against the verified Resend domain."),
                ("Email__ApiUrl", "Check for a test-only Resend endpoint override."),
                ("App__PublicSiteBaseUrl", "Email links need the public HTTPS base URL of the web app."),
                ("Marketing delivery events are refused", "Campaign delivery events are rejected. Verify the Resend marketing webhook signing configuration."),
                ("Campaigns are sent from the transactional", "Campaigns share the transactional account, so bounces can affect stay emails. Ask the deployment team to verify Email__MarketingApiKey and Email__MarketingFromAddress for a separate verified marketing account.")),
            "storage" => Guidance(description, "Check the storage provider, S3 endpoint and access configuration.",
                ("local disk", "Local files may be lost on redeployment. Confirm this is a temporary development or test setup."),
                ("Storage:Provider", "Check the configured provider. Persistent deployments require S3 storage."),
                ("Storage:S3:", "Verify the S3 service, region, credentials and separate public and private buckets."),
                ("Storage:PublicBaseUrl", "Check the public file base URL for this environment."),
                ("Storage:SignedUrlTtlMinutes", "Review the allowed lifetime of signed file links.")),
            "stripe" => Guidance(description, "Check payment configuration against this environment's Stripe account and mode.",
                ("Stripe__SecretKey", "Verify the Stripe server credential for this environment."),
                ("Stripe__PublishableKey", "Check the checkout publishable key."),
                ("different modes", "The server and checkout keys mix test and live modes. Development requires test mode."),
                ("Stripe__WebhookSecret", "Review the platform webhook signing configuration."),
                ("Stripe__ConnectWebhookSecret", "Review the separate Connect webhook signing configuration for direct booking confirmations."),
                ("Plans: ", "Check the Stripe price mapping for purchasable plans.")),
            "einvoicing" => Guidance(description, "Check which CasaZen invoicing configuration applies before diagnosing the channel.",
                ("missing Billing__VatNumber", "The legacy billing configuration lacks CasaZen's VAT number. Live plan checkout is blocked."),
                ("marked manual_required", "The legacy channel is unavailable. Paid invoices require manual handling. Verify issuance records before any action."),
                ("Sdi__ManualIssuanceAccepted is not set", "The legacy SdI provider is absent and live plan checkout is blocked. Review the channel with the billing team.")),
            "biometrics" => Guidance(description, "Verify identity model availability and integrity. Manual review remains available.",
                ("still loading", "Identity models are loading. Recheck after startup. Verifications go to an operator in the meantime."),
                ("cannot be used", "Identity checks go to an operator. Verify model files and configured checksums against approved artifacts."),
                ("could not be read", "Check the biometric and document reader settings. Identity checks go to an operator.")),
            "auth0" => Guidance(description, "Check Auth0 sign-in and role sync configuration separately.",
                ("Authentication is not configured", "Sign-in may fail. Verify the tenant host and API audience."),
                ("deprecated static", "Role sync uses an expiring token. Review the Auth0 Management API client configuration."),
                ("Management API client missing", "Role sync is unavailable. Check the machine-to-machine client for the Auth0 Management API.")),
            "vercel" => Guidance(description, "Custom domain activation depends on the Vercel Domains API.",
                ("Vercel__ApiToken", "Custom domains need Vercel__ApiToken scoped to the intended web project."),
                ("Vercel__ProjectId", "Check Vercel__ProjectId, the web project identifier for custom domain activation.")),
            "api-url" => Guidance(description, "Check the public API URL used for iCal calendar exports.",
                ("is missing", "iCal export links lack a public API base URL. Verify App__ApiBaseUrl for this environment."),
                ("is not an absolute", "iCal exports need an absolute public API URL without credentials, query parameters or fragments."),
                ("must use https", "iCal export links require the public HTTPS address of this environment's API.")),
            "legal" => Guidance(description, "Review legal document publication with the legal team against the approved versions.",
                ("no text file for this version", "Check the approved version's text file or external document link."),
                ("missing or invalid", "Verify the legal details required by the approved document templates."),
                ("placeholder", "Check the legal templates for unknown or malformed placeholders."),
                ("__EffectiveAt is not set", "Confirm missing effective dates with the legal team."),
                ("Subprocessor details still pending", "Confirm each pending subprocessor's legal entity, region and transfer mechanism with the legal team.")),
            "social" => Guidance(description, "Check the platform's optional social publishing provider configuration.",
                ("Social__Provider", "Check the selected publishing provider. Supported integrations are Meta and Ayrshare."),
                ("Social publishing (Meta)", "Verify Meta app credentials, permissions, API version and the registered redirect URL."),
                ("Social publishing (Ayrshare)", "Check the platform's Ayrshare API credential.")),
            "comuni" => Guidance(description, "Check the availability of the official ISTAT municipality data.",
                ("list is not imported", "Municipality selection and validation are unavailable. Check the approved ISTAT dataset import status."),
                ("pilot comune(s)", "Some supplier pilot municipalities are unavailable. Compare the configured codes with active ISTAT entries."),
                ("could not be checked", "Verify access to the ISTAT dataset before concluding an import is missing.")),
            _ => null,
        };

        return checks is null ? null : "The technical team reviews the backend deployment outside staff Settings. " + checks;
    }

    private static string PlatformInvoicing(IReadOnlyDictionary<string, object> data)
    {
        var advice = new List<string>
        {
            "For CasaZen's own invoices, open staff Settings → CasaZen invoicing (/app/admin/settings/invoicing)."
        };
        if (data.GetValueOrDefault("issuerReady") is false)
            advice.Add("Issuer setup is incomplete. Review fiscal details, address and invoice numbering.");
        if (data.GetValueOrDefault("channelDisabled") is true)
            advice.Add("Ask the deployment team to verify the SdI feature flags for this environment.");
        else if (data.GetValueOrDefault("hasToken") is false)
            advice.Add("The Openapi token is missing. An authorized administrator must configure it directly in Settings.");
        else if (data.GetValueOrDefault("channelReady") is false)
            advice.Add("The Openapi channel is unverified. Check the credential status and connection test for this environment.");
        if (data.GetValueOrDefault("sendingEnabled") is false)
            advice.Add("Sending is switched off.");
        var sandbox = data.GetValueOrDefault("sandbox");
        if (sandbox is false && data.GetValueOrDefault("preservationReady") is false)
            advice.Add(data.GetValueOrDefault("openapiStorage") is true
                ? "Check Openapi SDI legal storage permissions and verification for this issuer in Settings."
                : "Live sending lacks confirmed external legal preservation. Review the selected service in Settings.");
        if (advice.Count == 1)
            advice.Add("Review issuer details, the Openapi connection and sending prerequisites.");
        if (sandbox is true)
            advice.Add("Sandbox accepts test data only.");
        advice.Add("Keep development in sandbox. Never enable sending with incomplete or unverified setup.");
        return string.Join(" ", advice);
    }

    private static string Guidance(string description, string fallback, params (string Signal, string Advice)[] signals)
    {
        var advice = signals.Where(item => description.Contains(item.Signal, StringComparison.Ordinal))
            .Select(item => item.Advice);
        return string.Join(" ", advice.DefaultIfEmpty(fallback));
    }
}
