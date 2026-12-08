using Casazen.Core.Authorization;
using Casazen.Core.Marketing;
using Casazen.Core.Models;
using Casazen.Infrastructure.Data;

namespace Casazen.Infrastructure.Services;

public sealed class MarketingAudienceBreakdown(AppDbContext db, TimeProvider timeProvider) : IAudienceBreakdown
{
    public async Task<AudienceBreakdownCounts> BreakdownAsync(Condition condition, HostScope scope, Guid? propertyId, CancellationToken ct)
    {
        var counts = await new MarketingAudienceQuery(db, timeProvider).CountAsync(condition, scope, propertyId, ct);
        return new AudienceBreakdownCounts(Math.Max(counts.Matching, counts.Eligible), counts.Eligible, counts.Reachable, new Dictionary<string, int>());
    }
}
