using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Services;

/// <summary>
/// The settlement configuration of the owners, laid out as the property management software the agencies come from: per property the «Percentuale Property
/// Manager» rows, the «Ricavi per prenotazione», the monthly percent charges and the commission of each channel; the other companies of the organization that
/// issue the payment slips or the owner invoices, the company of each owner, and where their numbering starts.
/// </summary>
public interface IOwnerSettlementSettingsService
{
    Task<PropertySettlementSettings> GetAsync(Guid orgId, Guid propertyId, CancellationToken ct = default);

    /// <summary>Replaces the configuration of the property with <paramref name="settings"/>: a row with a known id is updated, a row without one is added, the rest removed.</summary>
    Task<PropertySettlementSettings> SaveAsync(Guid orgId, Guid propertyId, PropertySettlementSettings settings, string? userId, CancellationToken ct = default);

    Task<IReadOnlyList<SettlementCompany>> ListCompaniesAsync(Guid orgId, CancellationToken ct = default);

    Task<SettlementCompany> SaveCompanyAsync(Guid orgId, Guid? companyId, SettlementCompanyCommand command, string? userId, CancellationToken ct = default);

    Task DeleteCompanyAsync(Guid orgId, Guid companyId, CancellationToken ct = default);

    Task<SettlementCompany> SetLogoAsync(Guid orgId, Guid companyId, byte[] content, string? userId, CancellationToken ct = default);

    Task<SettlementCounters> GetCountersAsync(Guid orgId, Guid companyId, int year, CancellationToken ct = default);

    Task<SettlementCounters> SetCountersAsync(Guid orgId, Guid companyId, SettlementCountersCommand command, CancellationToken ct = default);

    Task<OwnerCompanies> GetOwnerCompaniesAsync(Guid orgId, Guid ownerId, CancellationToken ct = default);

    Task<OwnerCompanies> SetOwnerCompaniesAsync(Guid orgId, Guid ownerId, OwnerCompanies command, CancellationToken ct = default);
}

public sealed record PropertySettlementSettings(
    IReadOnlyList<SettlementRuleModel> Rules,
    IReadOnlyList<RevenueItemModel> RevenueItems,
    IReadOnlyList<PercentChargeModel> PercentCharges,
    IReadOnlyList<ChannelCommissionModel> ChannelCommissions);

public sealed record SettlementRuleModel(
    Guid? Id,
    IReadOnlyList<SettlementChannel> Channels,
    DateOnly ValidFrom,
    DateOnly? ValidTo,
    SettlementDateReference DateReference,
    decimal ManagerPercent,
    ManagerPercentBase PercentBase,
    bool DeductChannelCommission,
    bool DeductVat,
    decimal? StayVatPercent,
    SettlementParty CommissionsBorneBy,
    SettlementTaxTreatment WithholdingOnCommissions,
    bool CedolareSecca,
    bool SplitFeesInReceipt,
    SettlementDocumentTarget CleaningIn,
    SettlementDocumentTarget ExtrasIn,
    SettlementDocumentTarget TouristTaxIn,
    SettlementDocumentTarget CommissionsIn,
    decimal ChannelCommissionVatPercent,
    int Priority = 0,
    int? MinNights = null,
    int? MaxNights = null,
    decimal? MinimumFee = null,
    decimal? MaximumFee = null,
    bool ApplyDocumentRouting = false);

public sealed record RevenueItemModel(
    Guid? Id,
    string Name,
    decimal Amount,
    decimal VatPercent,
    RevenueItemFrequency Frequency,
    RevenueItemGuestBasis GuestBasis,
    SettlementParty IncludeIn,
    SettlementTaxTreatment WithholdingTreatment,
    bool IncludeInManagerPercent,
    IReadOnlyList<SettlementChannel> Channels,
    SettlementDateReference DateReference,
    DateOnly ValidFrom,
    DateOnly? ValidTo);

public sealed record PercentChargeModel(
    Guid? Id,
    string Description,
    decimal Percent,
    bool OnStay,
    bool OnCommissions,
    bool OnCleaning,
    decimal VatPercent,
    bool PercentIncludesVat,
    decimal? AmountPerBooking,
    string? Account,
    IReadOnlyList<SettlementChannel> Channels,
    SettlementDateReference DateReference,
    DateOnly ValidFrom,
    DateOnly? ValidTo,
    PercentChargeBasis Basis = PercentChargeBasis.PreviousTaxable);

public sealed record ChannelCommissionModel(Guid? Id, SettlementChannel Channel, decimal Percent, DateOnly ValidFrom, DateOnly? ValidTo);

public sealed record SettlementCompany(
    Guid Id,
    bool IsOrganization,
    string? LegalName,
    string CountryCode,
    DocumentRegime? DocumentRegime,
    string? VatNumber,
    string? FiscalCode,
    string? SwissVatNumber,
    bool VatRegistered,
    string? AddressStreet,
    string? AddressCivic,
    string? PostalCode,
    string? City,
    string? Province,
    string? FatturaPaRegimeCode,
    string? IssuerSdiRecipientCode,
    string? IssuerPec,
    string? Iban,
    string? Bic,
    string? LogoUrl,
    string? OwnerInvoiceSeries,
    int OwnerInvoiceNumberDigits,
    InvoiceSeriesPlacement OwnerInvoiceSeriesPlacement,
    IReadOnlyList<string> MissingFields);

/// <summary>
/// A company as it is written. For the organization's own profile only the bank BIC and the numbering format apply: the rest is the fiscal setup of the
/// organization, edited where it always was.
/// </summary>
public sealed record SettlementCompanyCommand
{
    public string? LegalName { get; init; }
    public string? CountryCode { get; init; }
    public DocumentRegime? DocumentRegime { get; init; }
    public string? VatNumber { get; init; }
    public string? FiscalCode { get; init; }
    public string? SwissVatNumber { get; init; }
    public bool VatRegistered { get; init; }
    public string? AddressStreet { get; init; }
    public string? AddressCivic { get; init; }
    public string? PostalCode { get; init; }
    public string? City { get; init; }
    public string? Province { get; init; }
    public string? FatturaPaRegimeCode { get; init; }
    public string? IssuerSdiRecipientCode { get; init; }
    public string? IssuerPec { get; init; }
    public string? Iban { get; init; }
    public string? Bic { get; init; }
    public string? OwnerInvoiceSeries { get; init; }
    public int OwnerInvoiceNumberDigits { get; init; }
    public InvoiceSeriesPlacement OwnerInvoiceSeriesPlacement { get; init; }
}

/// <summary>The last numbers used by a company: its payment slips and its owner invoices of <see cref="Year"/> (their series), so the next one follows the old software.</summary>
public sealed record SettlementCounters(Guid CompanyId, int Year, int SlipLastNumber, string OwnerInvoiceSeries, int OwnerInvoiceLastNumber);

public sealed record SettlementCountersCommand(int Year, int? SlipNextNumber, int? OwnerInvoiceNextNumber);

public sealed record OwnerCompanies(Guid? SlipCompanyId, Guid? InvoiceCompanyId);

public static class OwnerSettlementErrors
{
    public const string Invalid = "owner_settlement_invalid";
    public const string CompanyNotFound = "owner_settlement_company_not_found";
    public const string CompanyInUse = "owner_settlement_company_in_use";
    public const string CounterBelowUsed = "owner_settlement_counter_below_used";
    public const string LogoInvalid = "owner_settlement_logo_invalid";
}

public sealed record PropertySettlementPreview(IReadOnlyList<SettlementPreviewGroup> Groups, IReadOnlyList<string> Issues);

public sealed record SettlementPreviewGroup(
    Guid OwnerId, string Owner, string Currency, bool Closed, decimal Movement, IReadOnlyList<SettlementPreviewLine> Lines);

public sealed record SettlementPreviewLine(OwnerLedgerEntryType Type, string? Description, decimal Amount, bool Informational);
