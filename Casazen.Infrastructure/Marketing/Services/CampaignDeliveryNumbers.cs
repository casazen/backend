using Casazen.Core.Entities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Marketing.Services;

public sealed record CampaignDeliveryNumbers(int Sent, int Errors, int Bounced, int Unsubscribed, int? Visits)
{
    public static async Task<CampaignDeliveryNumbers> OfAsync(AppDbContext db, Campaign campaign, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(campaign);

        var metrics = await db.CampaignDeliveries.Where(d => d.OrgId == campaign.OrgId && d.CampaignId == campaign.Id)
            .GroupBy(d => d.CampaignId).Select(g => new
            {
                Bounced = g.Count(d => d.Bounced),
                Unsubscribed = g.Count(d => d.UnsubscribedAt != null)
            }).SingleOrDefaultAsync(ct);
        var assets = await db.MarketingAssets.AsNoTracking()
            .Where(a => a.OrgId == campaign.OrgId && a.CampaignId == campaign.Id && a.Destination != null)
            .Select(a => new { a.Id, a.Clicks })
            .ToListAsync(ct);
        // The visits are the total of our own redirect, which knows no recipient; a body without the link would show a false 0.
        var linked = assets.Where(a => campaign.Body.Contains($"/api/marketing/visit/{a.Id:D}", StringComparison.OrdinalIgnoreCase)).ToList();
        return new CampaignDeliveryNumbers(
            campaign.SentCount,
            campaign.ErrorCount,
            metrics?.Bounced ?? 0,
            metrics?.Unsubscribed ?? campaign.UnsubscribeCount,
            linked.Count == 0 ? null : linked.Sum(a => a.Clicks));
    }
}
