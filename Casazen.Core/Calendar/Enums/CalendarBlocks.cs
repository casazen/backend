namespace Casazen.Core.Entities.Enums;

/// <summary>
/// Why the dates of a manual block are closed (<see cref="CalendarBlockSource.Manual"/>, PC-09, A2-25): the host chooses
/// among the first three, <see cref="ModeChange"/> is written by CasaZen. Shown to the host only: the export to the OTAs
/// and the booking site say "taken", never why.
/// </summary>
public enum CalendarBlockReason
{
    Owner = 0,

    Maintenance = 1,

    Other = 2,

    ModeChange = 3,
}

public enum CalendarBlockSource
{
    ICalImport = 0,
    Manual = 1,

    /// <summary>
    /// The nights Octorate closes (stop sale, or no unit available on a day that is on sale) and that nothing else in CasaZen takes (no booking,
    /// no manual block, no iCal block), read from its calendar by the calendar sync (E02/F02/US01/T03, PO-16: inbound only). No feed: the key is
    /// <c>(PropertyId, ExternalUid)</c> (a unique filtered index), the UID is <c>octorate:{date of the first night}</c>. The host cannot remove
    /// it (it is not a manual block); it is never exported (no echo) and never turned into an OTA stay.
    /// </summary>
    Octorate = 2,
}
