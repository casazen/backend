namespace Casazen.Core.Entities.Enums;

/// <summary>
/// Legacy combined value of a lease: it mixed the contract type with the tax regime (A7-13), so "canone concordato under
/// the ordinary regime" had no value. Since LT-10 a lease stores <see cref="LeaseContractType"/> and
/// <see cref="LeaseTaxRegime"/>; this value is derived from them (<see cref="Casazen.Core.Leases.LeaseContractTerms.LegacyFiscalRegime"/>)
/// and still selects the contract template, the IMU notice and the cedolare advisory. Accepted as input only from
/// clients that do not send the contract type yet.
/// </summary>
public enum FiscalRegime
{
    CedolareSecca,

    RegimeOrdinario,

    CanoneConcordato
}

public enum ShortLetTaxRegime
{
    ShortLet = 1,

    NotShortLet = 2,
}

/// <summary>
/// STR fiscal regime for a property+tax year. Distinct from LTR <see cref="FiscalRegime"/> on leases.
/// Persisted as an integer: append new values at the end, never reorder.
/// </summary>
/// <remarks>
/// Rules (fiscale.md § CO-18): with no more than the configured number of apartments per taxpayer the host chooses
/// cedolare secca (<see cref="CedolareSecca21"/> for the one unit designated in the tax return, <see cref="CedolareSecca26"/>
/// for the others) or <see cref="IrpefOrdinaria"/>; <see cref="RegimeOrdinario"/> and <see cref="RegimeForfettario"/> are the
/// business (impresa) regimes, with partita IVA, where no OTA withholding applies.
/// </remarks>
public enum StrFiscalRegime
{
    CedolareSecca21 = 0,
    CedolareSecca26 = 1,

    RegimeOrdinario = 2,

    RegimeForfettario = 3,

    /// <summary>
    /// Ordinary IRPEF without partita IVA, the alternative to cedolare secca (fiscale.md C11). Not an impresa regime: the OTA
    /// withholding still applies. CasaZen does not compute the tax (it depends on the taxpayer's other income).
    /// </summary>
    IrpefOrdinaria = 4,
}

public enum WithholdingSource
{
    None = 0,
    AutoOta = 1,
    Manual = 2
}
