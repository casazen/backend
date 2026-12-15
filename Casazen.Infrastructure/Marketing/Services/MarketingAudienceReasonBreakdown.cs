using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

public sealed class MarketingAudienceReasonBreakdown(
    AppDbContext db,
    TimeProvider timeProvider,
    IConditionEvaluator conditionEvaluator,
    IOptions<GdprOptions> gdprOptions,
    IFeatureFlags? featureFlags = null) : IMarketingAudienceBreakdown
{
    public async Task<AudienceBreakdown> BreakdownAsync(
        Condition condition, HostScope scope, Guid? propertyId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(scope);

        var active = ConsentCollectionActive(gdprOptions.Value);
        if (!MarketingSegmentRules.IsValid(condition, conditionEvaluator))
            return AudienceBreakdown.Empty with { ConsentCollectionActive = active };

        var reasons = await new MarketingAudienceQuery(db, timeProvider, CrmReachability.For(featureFlags)).ReasonsAsync(condition, scope, propertyId, null, cancellationToken);
        var counts = CrmContactRules.AudienceReasons.ToDictionary(reason => reason, reason => reasons.Values.Count(value => value == reason));
        var reachable = counts[CrmContactRules.ReasonReachable];
        return new AudienceBreakdown(counts, reachable, reachable + counts[CrmContactRules.ReasonCapped], reasons.Count, active);
    }

    public static bool ConsentCollectionActive(GdprOptions options) =>
        GdprOptions.Normalize(options.MarketingConsentVersion) is not null && GdprOptions.Normalize(options.SoftOptInNoticeVersion) is not null;
}
