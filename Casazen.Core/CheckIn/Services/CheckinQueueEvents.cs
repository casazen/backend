using Casazen.Core.Entities.Enums;
using Casazen.Core.Operations.Services;

namespace Casazen.Core.CheckIn.Services;

public static class CheckinQueueEvents
{
    public const string IdentityToVerify = "checkin.identity_to_verify";
    public const string Incomplete48h = "checkin.incomplete_48h";

    public static IReadOnlyList<string> All { get; } = [IdentityToVerify, Incomplete48h];

    public static NotificationEventType PreferenceOf(string type) => type switch
    {
        IdentityToVerify => NotificationEventType.IdentityToVerify,
        Incomplete48h => NotificationEventType.CheckInIncompleteBeforeArrival,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown event of the check-in queue."),
    };

    // The same journey the queue shows decides the alert: an identity case that waits for the operator, a check-in still open inside the window
    // that blocks the arrival (48 hours unless the org chose otherwise).
    public static IEnumerable<string> Due(StayJourney journey)
    {
        ArgumentNullException.ThrowIfNull(journey);
        if (journey.Step(StayStepKeys.Identity) is { Text.Code: "identity_to_verify" })
            yield return IdentityToVerify;
        if (journey.ArrivalBlocked && journey.BlockedReason == StayStepKeys.CheckIn)
            yield return Incomplete48h;
    }
}
