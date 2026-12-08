using Casazen.Core.Authorization;
using Casazen.Core.Models;

namespace Casazen.Core.Services;

public interface IMarketingAudienceBreakdown
{
    Task<AudienceBreakdown> BreakdownAsync(Condition condition, HostScope scope, Guid? propertyId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Why the guests a group selects are or are not written to: one count per reason of <see cref="CrmContactRules.AudienceReasons"/>, every person
/// counted once under the best of its addresses, so the counts sum to <paramref name="Matching"/>; <paramref name="Reachable"/> and
/// <paramref name="Eligible"/> are the numbers of <see cref="AudienceReach"/>. <paramref name="ConsentCollectionActive"/> is false while the
/// versions of the consent texts are not configured (<c>Gdpr:MarketingConsentVersion</c>, <c>Gdpr:SoftOptInNoticeVersion</c>): no guest page,
/// checkout or welcome page can then collect a consent, and a group stays at zero whatever its rules.
/// </summary>
public sealed record AudienceBreakdown(
    IReadOnlyDictionary<string, int> Reasons,
    int Reachable,
    int Eligible,
    int Matching,
    bool ConsentCollectionActive)
{
    public static readonly AudienceBreakdown Empty = new(new Dictionary<string, int>(), 0, 0, 0, false);
}
