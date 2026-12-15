namespace Casazen.Core.Entities.Enums;

/// <summary>
/// Who issues the fiscal documents of an organization (<see cref="OrgFiscalIssuerProfile.IssuerMode"/>, FIS-02). Since the decision of the PO of
/// 2026-11-14 (P1, P2) CasaZen is always the issuer: <see cref="CasaZen"/> is the only mode the API accepts, every stored profile was moved to it by the
/// migration <c>AddSoleIssuerModel</c>, and the other two members are kept only so the numbers of old rows stay readable. Stored as a number: a value
/// never changes, a new one takes the next number.
/// </summary>
public enum DocumentIssuerMode
{
    /// <summary>The channel manager issued the documents and CasaZen read them. Retired: CasaZen issues and an Octorate document never blocks it.</summary>
    [Obsolete("Retired 2026-11-14, kept for stored rows: CasaZen is always the issuer.")]
    Octorate = 1,

    CasaZen = 2,

    [Obsolete("Retired 2026-11-14, kept for stored rows: the accountant only receives the exports.")]
    Accountant = 3,
}

/// <summary>
/// The fiscal regime of whoever issues the documents (<see cref="OrgFiscalIssuerProfile.DocumentRegime"/>, FIS-02): it decides which document the issuer
/// gives and the tax rule that goes with it (<c>FiscalDocuments:TaxRules</c>, chosen by country, regime and date). The first three are Italian, the last
/// two Swiss: the country of the profile decides which ones are valid (<c>FiscalDocumentRules.CountryOfRegime</c>). Stored as a number: a value never
/// changes, a new one takes the next number.
/// </summary>
public enum DocumentRegime
{
    PrivatePerson = 1,

    VatOrdinary = 2,

    VatFlatRate = 3,

    /// <summary>Switzerland: registered for the VAT (MWST), with its UID number and the suffix «IVA».</summary>
    SwissVatRegistered = 4,

    /// <summary>Switzerland: not registered for the VAT (below the threshold or exempt): its documents carry no VAT.</summary>
    SwissNotRegistered = 5,
}
