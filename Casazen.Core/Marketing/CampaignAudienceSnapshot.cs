namespace Casazen.Core.Marketing;

// Who the group reached at the send and why the others were left out, kept on the campaign so a campaign that reached nobody explains itself
// afterwards. Reasons maps a reason code of CrmContactRules.AudienceReasons (reachable excluded) to how many guests it left out.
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
