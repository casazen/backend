using Casazen.Core.Authorization;
using Casazen.Core.Models;

namespace Casazen.Core.Marketing;

// Who a group reaches and why the others are left out, as counts: written into the campaign at the send, so a campaign that reached nobody
// explains itself afterwards. Reasons maps a reason code (no consent, waiting for the confirmation, a channel address...) to how many guests it
// leaves out; an implementation that cannot tell the reasons apart leaves it empty.
public interface IAudienceBreakdown
{
    Task<AudienceBreakdownCounts> BreakdownAsync(Condition condition, HostScope scope, Guid? propertyId, CancellationToken ct);
}

public sealed record AudienceBreakdownCounts(int Matching, int Eligible, int Reachable, IReadOnlyDictionary<string, int> Reasons);

public sealed record CampaignAudienceSnapshot(
    DateTime At,
    int Matching,
    int Eligible,
    int Reachable,
    IReadOnlyDictionary<string, int> Reasons,
    int Sent,
    int Failed,
    int Suppressed,
    int Skipped);
