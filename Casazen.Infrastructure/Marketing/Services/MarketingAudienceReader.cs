using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;

namespace Casazen.Infrastructure.Marketing.Services;

// Reasons and ConsentCollectionActive are null while MarketingAudienceInsights is off.
public sealed record AudienceCount(int Reachable, int Eligible, int Matching, IReadOnlyDictionary<string, int>? Reasons = null, bool? ConsentCollectionActive = null);

public sealed class MarketingAudienceReader(
    AppDbContext db,
    ICampaignService campaigns,
    MarketingSystemSegmentService systemSegments,
    IMarketingAudienceBreakdown breakdown,
    IFeatureFlags flags)
{
    private bool InsightsOn => flags.IsEnabled(FeatureFlags.MarketingAudienceInsights);

    public async Task<List<GuestSegment>> GroupsAsync(HostScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        // The system groups are written when they are read, so a new house or a change of the catalog shows at once. Kept rows whose key left
        // the catalog (a house no longer let) are hidden: a campaign still uses them, and deleting a group deletes its campaigns.
        var systemKeys = InsightsOn ? await systemSegments.EnsureAsync(scope.OrgId, ct) : null;
        return (await GuestSegmentScope.VisibleAsync(db, scope, ct))
            .Where(s => s.SystemKey is null || systemKeys?.Contains(s.SystemKey) == true)
            .ToList();
    }

    public async Task<AudienceCount> CountAsync(HostScope scope, Guid segmentId, Guid? propertyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        if (!InsightsOn)
            return Of(await campaigns.PreviewReachAsync(segmentId, scope, propertyId, ct));

        var segment = await GuestSegmentScope.FindAsync(db, scope, segmentId, ct)
            ?? throw new DomainRuleException("segment_not_found", "segment_not_found");
        var condition = GuestSegmentScope.ConditionOf(segment)
            ?? throw new DomainRuleException("invalid_condition_json", "marketing_invalid_condition");
        return await BreakdownAsync(scope, condition, propertyId, ct);
    }

    public async Task<AudienceCount> CountAsync(HostScope scope, Condition condition, Guid? propertyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(condition);

        return InsightsOn
            ? await BreakdownAsync(scope, condition, propertyId, ct)
            : Of(await campaigns.PreviewConditionReachAsync(condition, scope, propertyId, ct));
    }

    // The counts come from the breakdown itself, so the reasons always add up to the numbers shown next to them.
    private async Task<AudienceCount> BreakdownAsync(HostScope scope, Condition condition, Guid? propertyId, CancellationToken ct)
    {
        var counted = await breakdown.BreakdownAsync(condition, scope, propertyId, ct);
        return new AudienceCount(counted.Reachable, counted.Eligible, Math.Max(counted.Matching, counted.Eligible), counted.Reasons, counted.ConsentCollectionActive);
    }

    private static AudienceCount Of(AudienceReach reach) => new(reach.Reachable, reach.Eligible, reach.Matching);
}
