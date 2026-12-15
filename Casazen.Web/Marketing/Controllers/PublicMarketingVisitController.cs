using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

public sealed record MarketingVisitBeacon(string? Source, Guid? Campaign);

internal static class MarketingVisits
{
    // The click counts only for a content the host let out: an approved post, or the e-mail of a campaign that was scheduled or sent.
    public static IQueryable<MarketingAsset> Countable(AppDbContext db, Guid id) =>
        db.MarketingAssets.IgnoreQueryFilters().Where(a => a.Id == id && a.Destination != null &&
            (a.ApprovedAt != null || db.Campaigns.IgnoreQueryFilters().Any(c => c.Id == a.CampaignId && c.OrgId == a.OrgId &&
                (c.Status == CampaignStatus.Scheduled || c.Status == CampaignStatus.Sending || c.Status == CampaignStatus.Sent ||
                 c.Status == CampaignStatus.Failed || c.Status == CampaignStatus.Approved))));

    public static async Task<bool> CountAsync(AppDbContext db, MarketingVisitCountLimiter counter, HttpContext http, IQueryable<MarketingAsset> query,
        Guid assetId, CancellationToken ct)
    {
        if (AutomatedVisit.IsAutomated(http.Request) || !counter.Counts(assetId, ClientIp.GetRateLimitKey(http))) return false;
        await query.ExecuteUpdateAsync(setters => setters.SetProperty(a => a.Clicks, a => a.Clicks + 1), ct);
        return true;
    }
}

// A post or a copied text links the public page itself (with utm_source=casazen and the content's id as utm_campaign), not the API address
// that counts and redirects: the page reports the visit here once it is open. The same rules as the redirect decide what counts, and the
// answer never says whether the content exists.
[ApiController]
[Route("api/public/marketing/visit")]
[AllowAnonymous]
public sealed class PublicMarketingVisitController(AppDbContext db, MarketingVisitCountLimiter counter) : ControllerBase
{
    public const string Source = "casazen";

    [HttpPost]
    [EnableRateLimiting(RateLimitPolicies.PublicMarketingVisit)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Visit(MarketingVisitBeacon beacon, CancellationToken ct)
    {
        if (!string.Equals(beacon.Source, Source, StringComparison.Ordinal) || beacon.Campaign is not { } id || id == Guid.Empty)
            return this.ApiProblem(StatusCodes.Status400BadRequest, "marketing_visit_invalid", "marketing_visit_invalid");
        var query = MarketingVisits.Countable(db, id);
        var destination = await query.AsNoTracking().Select(a => a.Destination).SingleOrDefaultAsync(ct);
        if (MarketingStudio.IsPublicUrl(destination)) await MarketingVisits.CountAsync(db, counter, HttpContext, query, id, ct);
        return NoContent();
    }
}
