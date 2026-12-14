namespace Casazen.Core.Entities.Enums;

/// <summary>
/// Through which channel an organization sends its electronic invoices to the SDI (decision of the product owner, 2026-12-04): its own
/// intermediary, or CasaZen's, whose cost is in the monthly subscription. Stored as its number: the values are explicit and never renumbered.
/// </summary>
public enum SdiChannel
{
    /// <summary>The organization uploads the XML to its own service and declares the document sent: CasaZen never sends for it.</summary>
    Own = 0,

    CasaZen = 1,
}
