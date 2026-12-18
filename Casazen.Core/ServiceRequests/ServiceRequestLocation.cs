namespace Casazen.Core.ServiceRequests;

public static class ServiceRequestLocation
{
    public const int MaxLength = 200;

    public static string? Normalize(string? location) =>
        string.IsNullOrWhiteSpace(location) ? null : location.Trim();

    // Without a property the supplier learns where to go only from this text. A service given to people (a guide, an event) can be
    // agreed on the phone; work on a place, a delivery or a vehicle handed over cannot.
    public static bool IsRequiredWithoutProperty(string category) =>
        WorkProofProfile.For(category)?.Kind is not (WorkProofProfile.GuestService or WorkProofProfile.Event);
}
