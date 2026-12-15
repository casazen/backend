namespace Casazen.Core.Entities.Enums;

public enum InvoiceDataSource
{
    Octorate = 1,

    /// <summary>What the guest answered to «Ti serve la fattura?» in the public check-in.</summary>
    CheckIn = 2,

    Host = 3,
}

public static class InvoiceDataPrecedence
{
    public static bool Outranks(InvoiceDataSource stored, InvoiceDataSource incoming) => (int)stored > (int)incoming;
}

public enum InvoiceRecipientKind
{
    Guest = 1,

    Company = 2,
}

/// <summary>
/// Status of an agency invoice (FatturaPA) issued to a property owner for monthly commission (ADR-019).
/// Phase 1: no automatic SDI transmission, status remains ToBeIssuedManually until agency downloads XML/PDF
/// and submits manually to SDI.
/// </summary>
public enum InvoiceStatus
{
    Draft,

    /// <summary>
    /// Invoice ready to be issued manually (Phase 1). No SDI provider configured or Swiss agency (Org.Country = "CH").
    /// Agency must download XML/PDF and submit to SDI manually.
    /// </summary>
    ToBeIssuedManually,

    Issued
}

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
