namespace Casazen.Core.Services;

public sealed record FiscalDelegationState(bool AddonActive, bool Delegated, DateTime? GrantedAt, DateTime? RevokedAt)
{
    public bool CanSubmit => AddonActive && Delegated && GrantedAt is not null;
}

public sealed record SupplierFiscalProfile(
    string? LegalName,
    string? VatNumber,
    string? FiscalCode,
    string? AddressStreet,
    string? AddressCivic,
    string? PostalCode,
    string? City,
    string? Province,
    string? CountryCode,
    string? FatturaPaRegimeCode,
    string? IssuerSdiRecipientCode,
    string? IssuerPec,
    bool VirtualStampConfirmed = false);

/// <summary>Authority to send and preserve the organization's invoices. CasaZen's own invoices are independent.</summary>
public interface IFiscalDelegationService
{
    Task<FiscalDelegationState> GetAsync(Guid orgId, CancellationToken ct = default);
    Task<FiscalDelegationState> SetAsync(Guid orgId, bool delegated, string userId, CancellationToken ct = default);
    Task<FiscalDelegationState> GetIssuerAsync(Guid orgId, Guid issuerProfileId, CancellationToken ct = default);
    Task<FiscalDelegationState> SetIssuerAsync(Guid orgId, Guid issuerProfileId, bool delegated, string userId, CancellationToken ct = default);
    Task<SupplierFiscalProfile> GetSupplierProfileAsync(Guid orgId, CancellationToken ct = default);
    Task<SupplierFiscalProfile> SaveSupplierProfileAsync(Guid orgId, SupplierFiscalProfile input, string userId, CancellationToken ct = default);
}
