namespace Casazen.Core.Entities.Enums;

public enum CoOwnerTaxReporting
{
    /// <summary>
    /// Everything on the co-owner who signed the mandate (the one whose mandate is in force: <c>DocumentPlanService</c> picks it, then the largest share): the default
    /// of a mandate that does not say (⚖ I6: «altrimenti sul firmatario»), and the value every mandate written before this field has.
    /// </summary>
    Signatory = 0,

    PerShare = 1,
}

/// <summary>
/// What kind of subject a property owner of the agency registry is (E10/F02/US02/T01, NF-109): a natural person or a legal entity
/// (a company, an association, a trust). It decides which fiscal identifier the owner accounting needs (a codice fiscale for a person,
/// a VAT number or a codice fiscale for an entity) and is not the tax regime (<see cref="OwnerTaxRegime"/>). Persisted as int, explicit
/// values: append-only, never reorder or reuse a value. <c>null</c> in the column means «not declared yet».
/// </summary>
public enum OwnerEntityKind
{
    NaturalPerson = 1,

    LegalEntity = 2,
}

/// <summary>
/// Tax regime of a property owner (ADR-012): private natural person or VAT holder (business / professional).
/// </summary>
public enum OwnerTaxRegime
{
    /// <summary>Natural person with no VAT number: subject to withholding tax (ritenuta d'acconto).</summary>
    Private = 0,

    /// <summary>VAT holder (business or professional): invoices instead of withholding.</summary>
    VatHolder = 1,
}
