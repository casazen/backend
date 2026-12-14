using System.Text.Json;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.BackgroundJobs;

public enum MarketingDeliveryOutcome
{
    SoftBounce,
    HardBounce,
    Complained,
    ProviderSuppressed,
}

public sealed class MarketingDeliveryEventJob(
    AppDbContext db,
    ISuppressionService suppressions,
    IBackgroundTenantScope tenantScope,
    ILogger<MarketingDeliveryEventJob> logger)
{
    // email.opened and email.clicked are left out on purpose: campaigns carry no tracking pixel and no per-recipient link.
    public static MarketingDeliveryOutcome? Classify(string? type, JsonElement data) => type switch
    {
        "email.complained" => MarketingDeliveryOutcome.Complained,
        "email.suppressed" => MarketingDeliveryOutcome.ProviderSuppressed,
        // Only a bounce Resend calls permanent suppresses: a list entry never expires, and a transient or unclassified one may be a full mailbox.
        "email.bounced" => IsPermanentBounce(data) ? MarketingDeliveryOutcome.HardBounce : MarketingDeliveryOutcome.SoftBounce,
        _ => null,
    };

    [AutomaticRetry(Attempts = 3)]
    public async Task RunAsync(Guid deliveryId, MarketingDeliveryOutcome outcome, CancellationToken cancellationToken)
    {
        var delivery = await db.CampaignDeliveries.IgnoreQueryFilters().AsNoTracking()
            .Where(d => d.Id == deliveryId)
            .Select(d => new { d.OrgId, d.CampaignId, d.ContactId })
            .SingleOrDefaultAsync(cancellationToken);
        if (delivery is null)
            return;

        tenantScope.EnterOrg(delivery.OrgId);
        if (outcome != MarketingDeliveryOutcome.Complained)
        {
            await db.CampaignDeliveries
                .Where(d => d.Id == deliveryId && d.OrgId == delivery.OrgId)
                .ExecuteUpdateAsync(set => set.SetProperty(d => d.Bounced, true), cancellationToken);
        }

        if (SuppressionSource(outcome) is not { } source)
            return;

        var valueHash = await db.GuestContacts.AsNoTracking()
            .Where(c => c.Id == delivery.ContactId && c.OrgId == delivery.OrgId)
            .Select(c => c.ValueHash)
            .SingleOrDefaultAsync(cancellationToken);
        if (string.IsNullOrEmpty(valueHash))
        {
            logger.LogWarning(
                "Delivery event {Outcome} not applied: the contact is gone. OrgId={OrgId}, CampaignId={CampaignId}, DeliveryId={DeliveryId}",
                outcome, delivery.OrgId, delivery.CampaignId, deliveryId);
            return;
        }

        await suppressions.AddByHashAsync(delivery.OrgId, valueHash, source, cancellationToken);
        if (outcome == MarketingDeliveryOutcome.Complained)
        {
            logger.LogWarning(
                "Spam report on a campaign e-mail: OrgId={OrgId}, CampaignId={CampaignId}, DeliveryId={DeliveryId}",
                delivery.OrgId, delivery.CampaignId, deliveryId);
        }
    }

    private static string? SuppressionSource(MarketingDeliveryOutcome outcome) => outcome switch
    {
        MarketingDeliveryOutcome.HardBounce => CrmContactRules.SuppressionSourceBounce,
        MarketingDeliveryOutcome.Complained => CrmContactRules.SuppressionSourceComplaint,
        MarketingDeliveryOutcome.ProviderSuppressed => CrmContactRules.SuppressionSourceProvider,
        _ => null,
    };

    private static bool IsPermanentBounce(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object
        && data.TryGetProperty("bounce", out var bounce) && bounce.ValueKind == JsonValueKind.Object
        && bounce.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String
        && string.Equals(kind.GetString(), "Permanent", StringComparison.OrdinalIgnoreCase);
}
