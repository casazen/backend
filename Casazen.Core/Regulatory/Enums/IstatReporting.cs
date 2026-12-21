namespace Casazen.Core.Entities.Enums;

/// <summary>
/// Whether the channel manager sends the regional ISTAT communication of a region (E21/F01/US01/T01, PO-03). The list of the regions the channel manager
/// covers is not public (D15), so every row starts <see cref="Unknown"/> and only a person of the platform staff who read the source moves it. Stored as an
/// integer: the values are explicit and never renumbered.
/// </summary>
public enum IstatCoverage
{
    Unknown = 0,

    /// <summary>The channel manager sends the ISTAT communication of the region once the host connects it in the panel.</summary>
    Covered = 1,

    NotCovered = 2,
}

/// <summary>
/// How often the portal of a region wants the ISTAT movement (E21/F01/US01/T01). Only <see cref="Monthly"/> carries a day (<c>DeadlineDay</c>, the day of the
/// following month) and only a month with that day becomes an ISTAT period item of the cockpit: a deadline is never guessed. Stored as an integer: the
/// values are explicit and never renumbered.
/// </summary>
public enum IstatDeadlineKind
{
    Unknown = 0,

    Daily = 1,

    Monthly = 2,
}

/// <summary>
/// What the host does next for the ISTAT communication of a property, worked out from whether the channel manager covers its region (E21/F01/US01/T01).
/// A code the client translates and turns into one action. Stored nowhere; the values are explicit and never renumbered.
/// </summary>
public enum IstatNextStep
{
    /// <summary>The region is covered: the host connects the ISTAT communication in the panel of the channel manager (the guided panel step).</summary>
    ConnectInPanel = 1,

    ManualPortal = 2,

    /// <summary>The coverage is not verified («da verificare»): the host asks support, with the assist context of the ISTAT panel step.</summary>
    AskSupport = 3,
}
