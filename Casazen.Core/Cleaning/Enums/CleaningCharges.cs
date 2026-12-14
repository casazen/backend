namespace Casazen.Core.Entities.Enums;

/// <summary>
/// How the final cleaning is taxed (⚖ C2, a prudent default to be confirmed by an accountant): as an accessory of the stay (the VAT of the stay), or as
/// a service of its own (the rate of the rule for the cleaning). Stored as a number.
/// </summary>
public enum CleaningFeeTreatment
{
    /// <summary>An accessory of the stay: the same VAT as the stay (3.8% in Switzerland). The default.</summary>
    FollowsStay = 1,

    Service = 2,
}

/// <summary>
/// How the cleaning of a stay is recharged to the owner under the mandate (E14/F01/US02/T01, ⚖ I13, NF-114): a field of the mandate, read by the posting of the owner ledger and
/// shown by the mandate API. Persisted as int, explicit values: append-only, never reorder or reuse one. A mandate written before the field stores none, which reads as
/// <see cref="FlatRate"/> (<c>OwnerMandateRules.CleaningRechargeModeOf</c>, the one definition).
/// </summary>
public enum CleaningRechargeMode
{
    FlatRate = 1,

    ActualCost = 2,
}

/// <summary>
/// What the agency answered to «La ditta di pulizie ha applicato l'IVA su questa fattura?» for a cleaning request recharged to the owner (FIX/BE-CLEANING-VAT,
/// decision 4 of 20/11/2026): on the recharge to the owner the cleaning follows the VAT of the supplier. Stored by number on
/// <see cref="ServiceRequest.SupplierVat"/>; the API writes the name.
/// </summary>
public enum CleaningSupplierVat
{
    Applied = 1,

    /// <summary>«No, senza IVA»: the supplier applied no VAT (below the Swiss threshold, a flat-rate regime): the recharge carries none.</summary>
    NotApplied = 2,

    Unknown = 3,
}
