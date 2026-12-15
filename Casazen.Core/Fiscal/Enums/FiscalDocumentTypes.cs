namespace Casazen.Core.Entities.Enums;

public enum FiscalDocumentKind
{
    Invoice = 1,

    Receipt = 2,

    CreditNote = 3,

    Proforma = 4,
}

public enum FiscalDocumentPaymentState
{
    Unknown = 0,

    ToCollect = 1,

    Paid = 2,
}

public enum FiscalDocumentPurpose
{
    GuestStay = 1,

    OwnerInvoice = 2,

    SelfBilling = 3,

    GuestExtraSupplement = 4,
}

public enum FiscalDocumentSource
{
    CasaZen = 1,

    Octorate = 2,
}

public enum FiscalDocumentStatus
{
    Draft = 1,

    Issued = 2,

    /// <summary>
    /// A draft that was dropped; it consumed no number. Two documents that were numbered end here too, and keep what they hold for the history (FIX/BE-TD17-JOB-EXIT): the TD17 the SDI rejected that a correction
    /// replaced (its display number, never its sequence number), and the replacement draft of such a TD17 that was closed as «non più dovuta» (<c>FiscalDocument.ClosedNotDueAt</c>), which keeps its sequence
    /// number: that number is never given again.
    /// </summary>
    Discarded = 3,
}

/// <summary>
/// The kind of a line of a fiscal document (D3 of the analysis of 2026-11-14): the tax rule gives a VAT rate (and, in Italy, a nature code) to each
/// type. Stored as a number: a value never changes, a new one takes the next free number.
/// </summary>
public enum FiscalLineType
{
    Accommodation = 1,

    Cleaning = 2,

    ExtraService = 3,

    /// <summary>The tourist tax collected for the comune or the canton: outside the VAT.</summary>
    TouristTax = 4,

    Commission = 5,

    Recharge = 6,

    /// <summary>An expense advanced in the name and on behalf of the owner (art. 15): outside the VAT.</summary>
    AdvancedExpense = 7,

    Other = 99,
}

public enum FiscalPaymentChannel
{
    Unknown = 0,

    CasaZen = 1,

    Portal = 2,

    Outside = 3,
}
