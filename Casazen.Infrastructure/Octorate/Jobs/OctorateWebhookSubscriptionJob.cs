using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Jobs;

public sealed record OctorateWebhookSubscriptionRun(int InPlace, int Registered, int Failed, bool Checked);

// Octorate support (2026-12-09): the subscriptions are made once for the whole application, one for each event, with the OAuth token of any
// authorized structure, and they hold for every structure connected now or later. The check runs every day so a subscription removed on
// Octorate's side comes back; it only adds, because a subscription to another address may be another environment's.
public class OctorateWebhookSubscriptionJob(
    AppDbContext db,
    IOctorateApiClient client,
    IOctorateOrgScope scope,
    OctorateWebhookVerifier verifier,
    IConfiguration configuration,
    IFeatureFlags featureFlags,
    ILogger<OctorateWebhookSubscriptionJob> logger)
{
    public const string RecurringJobId = "octorate-webhook-subscriptions";

    public const string Cron = "40 4 * * *";

    public const int LockTimeoutSeconds = 300;

    internal const int MaxStructuresTried = 5;

    public static IReadOnlyList<string> Events { get; } =
    [
        OctorateWebhookEvents.ReservationCreated,
        OctorateWebhookEvents.ReservationConfirmed,
        OctorateWebhookEvents.ReservationChange,
        OctorateWebhookEvents.ReservationCancelled,
        OctorateWebhookEvents.ContentNotification,
        OctorateWebhookEvents.ChatMessageReceived,
    ];

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    [DisableConcurrentExecution(timeoutInSeconds: LockTimeoutSeconds)]
    public async Task ExecuteAsync(CancellationToken cancellationToken) => await EnsureAsync(cancellationToken);

    public async Task<OctorateWebhookSubscriptionRun> EnsureAsync(CancellationToken ct)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.OctorateConnector) || !featureFlags.IsEnabled(FeatureFlags.OctorateWebhookSubscriptions))
            return new OctorateWebhookSubscriptionRun(0, 0, 0, Checked: false);

        if (Endpoint() is not { } endpoint)
        {
            logger.LogWarning(
                "Octorate webhook subscriptions not checked: App:ApiBaseUrl is not an https address or Octorate:WebhookSecret is not usable");
            return new OctorateWebhookSubscriptionRun(0, 0, 0, Checked: false);
        }

        var connections = db.OctorateConnections.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);
        var structures = await db.OctorateListingMappings
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Where(m => m.Status == OctorateMappingStatus.Confirmed
                        && connections.Any(c => c.Id == m.ConnectionId && c.OrgId == m.OrgId && c.Status == OctorateConnectionStatus.Connected))
            .Select(m => new { m.OrgId, m.OctorateAccommodationId })
            .Distinct()
            .OrderBy(m => m.OrgId).ThenBy(m => m.OctorateAccommodationId)
            .Take(MaxStructuresTried)
            .ToListAsync(ct);

        foreach (var structure in structures)
        {
            using (scope.Use(structure.OrgId))
            using (scope.UseAccommodation(structure.OctorateAccommodationId))
            {
                OctorateWebhookSubscription[] existing;
                try
                {
                    existing = await client.GetWebhookSubscriptionsAsync(ct);
                }
                catch (OctorateException ex)
                {
                    logger.LogWarning(
                        "Octorate webhook subscriptions: the token of org {OrgId} cannot read them ({Error}), the next structure is tried",
                        structure.OrgId, ex.GetType().Name);
                    continue;
                }

                return await AddMissingAsync(existing, endpoint, structure.OrgId, ct);
            }
        }

        logger.LogWarning("Octorate webhook subscriptions not checked: no connected structure could read them ({Tried} tried)", structures.Count);
        return new OctorateWebhookSubscriptionRun(0, 0, 0, Checked: false);
    }

    private async Task<OctorateWebhookSubscriptionRun> AddMissingAsync(
        OctorateWebhookSubscription[] existing, string endpoint, Guid orgId, CancellationToken ct)
    {
        int inPlace = 0, registered = 0, failed = 0;
        foreach (var eventName in Events)
        {
            if (existing.Any(s => s.EventName == eventName && s.Enabled != false && SameAddress(s.Endpoint, endpoint)))
            {
                inPlace++;
                continue;
            }

            try
            {
                await client.SubscribeWebhookAsync(eventName, endpoint, ct);
                registered++;
            }
            catch (OctorateException ex)
            {
                failed++;
                logger.LogWarning("Octorate webhook subscription {EventType} not made with the token of org {OrgId} ({Error})", eventName, orgId, ex.GetType().Name);
            }
        }

        var elsewhere = existing.Count(s => s.Endpoint is not null && !SameAddress(s.Endpoint, endpoint));
        logger.LogInformation(
            "Octorate webhook subscriptions: {InPlace} in place, {Registered} registered, {Failed} failed, {Elsewhere} to other addresses left as they are",
            inPlace, registered, failed, elsewhere);
        return new OctorateWebhookSubscriptionRun(inPlace, registered, failed, Checked: true);
    }

    // The address carries the secret the webhook checks: it is built here and never logged.
    private string? Endpoint()
    {
        if (!verifier.HasUsableSecret
            || configuration["App:ApiBaseUrl"]?.Trim().TrimEnd('/') is not { Length: > 0 } apiBase
            || !Uri.TryCreate(apiBase, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        return $"{apiBase}/api/webhooks/octorate/{Uri.EscapeDataString(verifier.ConfiguredSecret!)}";
    }

    // The example answer of the OpenAPI gives the endpoint without its scheme.
    internal static bool SameAddress(string? stored, string endpoint) =>
        stored is not null && string.Equals(WithoutScheme(stored), WithoutScheme(endpoint), StringComparison.Ordinal);

    private static string WithoutScheme(string address)
    {
        var trimmed = address.Trim().TrimEnd('/');
        var separator = trimmed.IndexOf("://", StringComparison.Ordinal);
        return separator >= 0 ? trimmed[(separator + 3)..] : trimmed;
    }
}
