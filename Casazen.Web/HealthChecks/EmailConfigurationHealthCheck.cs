using Casazen.Core.Features;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External;
using Casazen.Web.Configuration;
using Casazen.Web.Controllers;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Casazen.Web.HealthChecks;

/// <summary>
/// Email provider and public links (FD-13). Outside Development and Testing both are validated at startup, so this
/// check reports <c>degraded</c> only where the app may run without them (emails are skipped with a warning). With
/// <c>Features:CrmMarketing</c> on it also reports what campaigns lack: the signing secret of the Resend webhook and the separate
/// marketing account. The description names variables, never values.
/// </summary>
public sealed class EmailConfigurationHealthCheck(
    IOptions<EmailOptions> emailOptions,
    PublicSiteLinks publicSiteLinks,
    IConfiguration configuration,
    IFeatureFlags featureFlags)
    : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var problems = new List<string>(EmailOptionsValidator.GetErrors(emailOptions.Value));
        if (!publicSiteLinks.IsConfigured)
            problems.Add("App__PublicSiteBaseUrl is missing or invalid: links in emails cannot be built.");

        var marketing = featureFlags.IsEnabled(FeatureFlags.CrmMarketing) ? MarketingProblems() : [];
        if (problems.Count == 0 && marketing.Count == 0)
            return Task.FromResult(HealthCheckResult.Healthy("Email provider and public links configured."));

        var sentences = new List<string>();
        if (problems.Count > 0)
            sentences.Add("Emails are not sent: " + string.Join(" ", problems));
        sentences.AddRange(marketing);
        return Task.FromResult(HealthCheckResult.Degraded(string.Join(" ", sentences)));
    }

    private List<string> MarketingProblems()
    {
        var problems = new List<string>();
        var secret = configuration[MarketingDeliveryWebhookController.SecretKey];
        // The same test the webhook applies, so the check never calls a working secret broken (the bare base64 key is still accepted there).
        if (RequiredConfiguration.IsMissing(secret) || !ResendWebhookSignature.HasUsableKey(secret))
        {
            problems.Add(
                "Marketing delivery events are refused: Email__MarketingWebhookSecret is missing or is not a usable signing secret " +
                "(copy the whsec_… value Resend shows for the webhook).");
        }

        if (!emailOptions.Value.IsMarketingAccountConfigured)
        {
            problems.Add(
                "Campaigns are sent from the transactional Resend account: a spam report or a bounce on a campaign also stops the stay e-mails of " +
                "that guest. Set Email__MarketingApiKey (re_…) and Email__MarketingFromAddress of a separate Resend account.");
        }

        return problems;
    }
}
