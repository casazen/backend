namespace Casazen.Core.Entities.Enums;

/// <summary>
/// How the host is handed over to the Octorate panel and gets back to the step it left (NF-107). Stored as its number in
/// <c>OnboardingPanelSteps.HandoffMode</c>; every member has an explicit value and an existing number never changes.
/// </summary>
public enum PanelHandoffMode
{
    RedirectCallback = 1,

    ManagedWindow = 2,
}

/// <summary>
/// The steps Octorate lets a host do only from its own panel (NF-107, ONB-04): CasaZen guides the host there and back, and checks the result
/// where the panel allows it. Stored as its number in <c>OnboardingPanelSteps.Kind</c>; every member has an explicit value and an existing
/// number never changes.
/// </summary>
public enum PanelStepKind
{
    PoliceConnection = 1,

    IstatConnection = 2,

    ChannelAccess = 3,
}

public enum PanelStepStatus
{
    Started = 1,

    Verified = 2,

    Confirmed = 3,

    NotValid = 4,

    AssistRequested = 5,
}
