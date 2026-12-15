using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Casazen.Web.HealthChecks;

public sealed class EInvoicingConfigurationHealthCheck(
    IConfiguration configuration,
    ISdiEInvoiceProvider sdiProvider,
    IFeatureFlags? flags = null,
    PlatformBillingSettingsService? settings = null) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (flags?.IsEnabled(FeatureFlags.PlatformFiscalAutomation) == true)
        {
            var setup = settings is null ? null : await settings.GetAsync(cancellationToken);
            return setup is { IssuerReady: true, ChannelReady: true, Settings.Enabled: true }
                && (setup.Sandbox || setup.PreservationReady)
                ? HealthCheckResult.Healthy("Platform Openapi invoicing configured.")
                : HealthCheckResult.Degraded("Complete invoice setup in staff settings.", data: setup is null ? null :
                    new Dictionary<string, object>
                    {
                        ["issuerReady"] = setup.IssuerReady,
                        ["channelReady"] = setup.ChannelReady,
                        ["sendingEnabled"] = setup.Settings.Enabled,
                        ["preservationReady"] = setup.PreservationReady,
                        ["openapiStorage"] = setup.Settings.Preservation == "openapi",
                        ["hasToken"] = setup.HasToken,
                        ["channelDisabled"] = setup.Problems.Contains("channel_disabled"),
                        ["sandbox"] = setup.Sandbox,
                    });
        }

        var problems = new List<string>();
        if (RequiredConfiguration.IsMissing(configuration["Billing:VatNumber"]))
            problems.Add("missing Billing__VatNumber (CasaZen VAT number): the live plan checkout stays closed.");

        if (sdiProvider.IsConfigured)
        {
            return problems.Count == 0
                ? HealthCheckResult.Healthy($"SDI e-invoicing provider '{sdiProvider.Name}' configured.")
                : HealthCheckResult.Degraded(string.Join(" ", problems));
        }

        problems.Insert(
            0,
            configuration.GetValue(BillingEntryGate.ManualIssuanceAcceptedKey, false)
                ? "No SDI e-invoicing provider: paid platform invoices are marked manual_required and must be issued by hand (Sdi__ManualIssuanceAccepted=true)."
                : "No SDI e-invoicing provider and Sdi__ManualIssuanceAccepted is not set: the live plan checkout stays closed.");
        return HealthCheckResult.Degraded(string.Join(" ", problems));
    }
}
