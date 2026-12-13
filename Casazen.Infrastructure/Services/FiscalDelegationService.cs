using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed class FiscalDelegationService(AppDbContext db, IFiscalAddonService addon, TimeProvider clock) : IFiscalDelegationService
{
    // SupplierOrgId can differ from the host tenant of the same login. The controller resolves the linked
    // organization, never a request parameter. Explicitly exclude every property-owner profile.
    private IQueryable<OrgFiscalIssuerProfile> Profiles(Guid orgId) => db.OrgFiscalIssuerProfiles
        .IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).OfOrganization(orgId);

    public async Task<FiscalDelegationState> GetAsync(Guid orgId, CancellationToken ct = default)
    {
        var p = await Profiles(orgId).AsNoTracking().SingleOrDefaultAsync(ct);
        var vat = await VatAsync(orgId, ct);
        return new FiscalDelegationState(await addon.IsActiveAsync(orgId, ct), Effective(p, vat),
            p?.SdiDelegationGrantedAt, p?.SdiDelegationRevokedAt);
    }

    private Task<string?> VatAsync(Guid orgId, CancellationToken ct) =>
        db.Orgs.AsNoTracking().Where(o => o.Id == orgId && o.HasPartitaIva).Select(o => o.PartitaIvaNumber).SingleOrDefaultAsync(ct);

    private static bool Effective(OrgFiscalIssuerProfile? p, string? vat) =>
        p is { SdiDelegationGrantedAt: not null, SdiDelegationRevokedAt: null, CountryCode: "IT" }
        && !string.IsNullOrWhiteSpace(vat) && p.SdiDelegationVatNumber == vat;

    public async Task<FiscalDelegationState> SetAsync(Guid orgId, bool delegated, string userId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.OrgFiscalRegime, orgId.ToString("N")));
        var profile = await Profiles(orgId).SingleOrDefaultAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        if (delegated)
        {
            if (!await addon.IsActiveAsync(orgId, ct))
                throw new DomainRuleException("fiscal_addon_required", "FiscalAddonRequired");
            var vat = await VatAsync(orgId, ct);
            if (profile is null || profile.CountryCode != "IT" || string.IsNullOrWhiteSpace(vat)
                || string.IsNullOrWhiteSpace(profile.LegalName) || string.IsNullOrWhiteSpace(profile.AddressStreet)
                || string.IsNullOrWhiteSpace(profile.City) || string.IsNullOrWhiteSpace(profile.PostalCode)
                || string.IsNullOrWhiteSpace(profile.Province))
                throw Incomplete();
            if (!Effective(profile, vat))
            {
                AppendAudit(db, profile, userId, now, "granted");
                profile.SdiDelegationGrantedAt = now;
                profile.SdiDelegationGrantedBy = userId;
                profile.SdiDelegationVatNumber = vat;
                profile.SdiDelegationRevokedAt = null;
                profile.SdiDelegationRevokedBy = null;
            }
        }
        else if (profile is not null)
        {
            Revoke(db, profile, userId, now, vatChanged: false);
        }

        await db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        return await GetAsync(orgId, ct);
    }

    // Append in the same SaveChanges as the grant or revocation. No tax data in the audit trail.
    private static void AppendAudit(AppDbContext db, OrgFiscalIssuerProfile profile, string userId, DateTime now, string change) =>
        db.RegulatoryDataAuditEntries.Add(new RegulatoryDataAuditEntry
        {
            EntityType = nameof(OrgFiscalIssuerProfile),
            EntityId = profile.Id,
            Action = RegulatoryAuditAction.Updated,
            ChangedByUserId = userId,
            OccurredAt = now,
            Changes = $"sdi-submission-and-preservation/v1 {change}",
        });

    internal static void Revoke(AppDbContext db, OrgFiscalIssuerProfile profile, string userId, DateTime now, bool vatChanged)
    {
        if (profile.SdiDelegationGrantedAt is null || profile.SdiDelegationRevokedAt.HasValue)
            return;
        AppendAudit(db, profile, userId, now, vatChanged ? "revoked-vat-change" : "revoked");
        profile.SdiDelegationRevokedAt = now;
        profile.SdiDelegationRevokedBy = userId;
    }

    public async Task<SupplierFiscalProfile> GetSupplierProfileAsync(Guid orgId, CancellationToken ct = default)
    {
        var org = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == orgId && o.OrgType == OrgType.Supplier, ct);
        var p = await Profiles(orgId).AsNoTracking().SingleOrDefaultAsync(ct);
        return new SupplierFiscalProfile(p?.LegalName ?? org.LegalName, org.PartitaIvaNumber, org.FiscalCode,
            p?.AddressStreet, p?.AddressCivic, p?.PostalCode, p?.City, p?.Province, p?.CountryCode ?? "IT",
            p?.FatturaPaRegimeCode, p?.IssuerSdiRecipientCode, p?.IssuerPec, p?.VirtualStampConfirmed ?? false);
    }

    public async Task<SupplierFiscalProfile> SaveSupplierProfileAsync(
        Guid orgId, SupplierFiscalProfile input, string userId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var failures = new List<InvoiceDataFailure>();
        var data = DocumentIssuerService.Normalize(new SaveIssuerSettingsCommand
        {
            LegalName = input.LegalName,
            AddressStreet = input.AddressStreet,
            AddressCivic = input.AddressCivic,
            PostalCode = input.PostalCode,
            City = input.City,
            Province = input.Province,
            CountryCode = input.CountryCode,
            FatturaPaRegimeCode = input.FatturaPaRegimeCode,
            IssuerSdiRecipientCode = input.IssuerSdiRecipientCode,
            IssuerPec = input.IssuerPec,
        }, failures);
        var vat = OwnerIssuerProfileService.VatNumberOf(input.VatNumber, failures);
        var fiscalCode = OwnerIssuerProfileService.FiscalCodeOf(input.FiscalCode, failures);
        if (data.FatturaPaRegimeCode is not (null or "RF01" or "RF19"))
            failures.Add(new InvoiceDataFailure(DocumentIssuerErrorCodes.FieldInvalid, IssuerFields.FatturaPaRegimeCode));
        if (failures.Count > 0)
            throw DocumentIssuerService.FieldsInvalid(failures);
        if (data.CountryCode != "IT" || vat is null || data.LegalName is null || data.AddressStreet is null
            || data.City is null || data.Province is null || data.PostalCode is null || data.FatturaPaRegimeCode is null)
            throw Incomplete();

        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.OrgFiscalRegime, orgId.ToString("N")));
        var org = await db.Orgs.SingleAsync(o => o.Id == orgId && o.OrgType == OrgType.Supplier, ct);
        var profile = await Profiles(orgId).SingleOrDefaultAsync(ct);
        if (profile is null)
        {
            profile = new OrgFiscalIssuerProfile { OrgId = orgId };
            db.OrgFiscalIssuerProfiles.Add(profile);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        if (org.PartitaIvaNumber != vat)
            Revoke(db, profile, userId, now, vatChanged: true);
        org.HasPartitaIva = true;
        org.PartitaIvaNumber = vat;
        org.FiscalCode = fiscalCode;
        org.UpdatedAt = now;
        profile.LegalName = data.LegalName;
        profile.AddressStreet = data.AddressStreet;
        profile.AddressCivic = data.AddressCivic;
        profile.PostalCode = data.PostalCode;
        profile.City = data.City;
        profile.Province = data.Province;
        profile.CountryCode = data.CountryCode;
        profile.FatturaPaRegimeCode = data.FatturaPaRegimeCode;
        profile.DocumentRegime = data.FatturaPaRegimeCode == "RF19" ? DocumentRegime.VatFlatRate : DocumentRegime.VatOrdinary;
        profile.VatRegistered = true;
        profile.IssuerSdiRecipientCode = data.IssuerSdiRecipientCode;
        profile.IssuerPec = data.IssuerPec;
        profile.VirtualStampConfirmed = data.FatturaPaRegimeCode == "RF19" && input.VirtualStampConfirmed;
        profile.ConfirmedAt = now;
        profile.UpdatedAt = now;
        profile.UpdatedByUserId = userId;
        await db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        return await GetSupplierProfileAsync(orgId, ct);
    }

    private static DomainRuleException Incomplete() =>
        new(DocumentIssuerErrorCodes.ProfileIncomplete, DocumentIssuerErrorCodes.MessageKeyOf(DocumentIssuerErrorCodes.ProfileIncomplete));
}
