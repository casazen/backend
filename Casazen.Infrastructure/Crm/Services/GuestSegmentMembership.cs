using Casazen.Core.Authorization;
using Casazen.Core.Crm.Contracts;
using Casazen.Core.Features;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Casazen.Infrastructure.Crm.Services;

public sealed class GuestSegmentMembership(AppDbContext db, TimeProvider timeProvider, IFeatureFlags? featureFlags = null) : IGuestSegmentMembership
{
    public async Task<IQueryable<Guid>?> ProfileIdsAsync(HostScope scope, Guid segmentId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var segment = await GuestSegmentScope.FindAsync(db, scope, segmentId, cancellationToken);
        var condition = segment is null ? null : GuestSegmentScope.ConditionOf(segment);
        if (condition is null || !MarketingSegmentRules.IsValid(condition, new ConditionEvaluator(NullLogger<ConditionEvaluator>.Instance)))
            return null;

        var audience = new MarketingAudienceQuery(db, timeProvider, CrmReachability.For(featureFlags));
        return (await audience.MatchingAsync(condition, scope, null, cancellationToken)).Select(profile => profile.Id);
    }
}
