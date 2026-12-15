using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Payments;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public class BillingEntryGate(
    IConfiguration configuration,
    IWebHostEnvironment environment,
    ISdiEInvoiceProvider sdiProvider,
    ILogger<BillingEntryGate> logger,
    IFeatureFlags? flags = null,
    PlatformBillingSettingsService? settings = null) : IBillingEntryGate
{
    public const string ManualIssuanceAcceptedKey = "Sdi:ManualIssuanceAccepted";

    public async Task AssertCanChargeAsync(CancellationToken cancellationToken = default)
    {
        if (environment.IsDevelopment() || environment.IsEnvironment("Testing"))
            return;

        // Test-mode keys (sk_test_ / rk_test_) charge nobody: the Railway test environment runs as Staging and tests the
        // billing without the invoicing prerequisites (PL-11, A1-31). A test key never reaches Production (the startup
        // refuses it, BillingConfiguration): the gate stays closed there anyway.
        if (StripeKeyModes.Of(configuration["Stripe:SecretKey"]) == StripeKeyMode.Test)
        {
            if (environment.IsProduction())
                throw new BillingGateClosedException();

            logger.LogWarning("Billing entry gate bypassed for Stripe test secret key (non-production)");
            return;
        }

        if (flags?.IsEnabled(FeatureFlags.PlatformFiscalAutomation) == true)
        {
            var setup = settings is null ? null : await settings.GetAsync(cancellationToken);
            if (setup is { Sandbox: false, IssuerReady: true, ChannelReady: true, Settings: { Enabled: true, Preservation: "external" } })
                return;

            logger.LogWarning("Billing entry gate closed: platform Openapi invoicing unavailable for live charges");
            throw new BillingGateClosedException();
        }

        var vatNumber = configuration["Billing:VatNumber"];
        var eInvoicingDecided = sdiProvider.IsConfigured || configuration.GetValue(ManualIssuanceAcceptedKey, false);
        if (string.IsNullOrWhiteSpace(vatNumber) || !eInvoicingDecided)
        {
            logger.LogWarning(
                "Billing entry gate closed: Billing__VatNumber {VatNumberState}, SDI provider {SdiProvider}, manual issuance accepted {ManualAccepted}",
                string.IsNullOrWhiteSpace(vatNumber) ? "missing" : "set",
                sdiProvider.IsConfigured ? sdiProvider.Name : "not configured",
                configuration.GetValue(ManualIssuanceAcceptedKey, false));
            throw new BillingGateClosedException();
        }
    }
}
