using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed class FiscalDelegationService(AppDbContext db, IFiscalAddonService addon, TimeProvider clock,
    WorkspaceSdiBillingService? billing = null) : IFiscalDelegationService
{
    // SupplierOrgId can differ from the host tenant of the same login. The controller resolves the linked
    // organization, never a request parameter. Explicitly exclude every property-owner profile.
    private IQueryable<OrgFiscalIssuerProfile> Profiles(Guid orgId) => db.OrgFiscalIssuerProfiles
        .IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).OfOrganization(orgId);

    public Task<FiscalDelegationState> GetAsync(Guid orgId, CancellationToken ct = default) =>
        GetProfileAsync(orgId, null, ct);

    public Task<FiscalDelegationState> GetIssuerAsync(Guid orgId, Guid issuerProfileId, CancellationToken ct = default) =>
        GetProfileAsync(orgId, issuerProfileId, ct);

    private IQueryable<OrgFiscalIssuerProfile> Profile(Guid orgId, Guid? issuerProfileId) =>
        issuerProfileId is not { } id ? Profiles(orgId) : db.OrgFiscalIssuerProfiles
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(p => p.OrgId == orgId && p.Id == id && (p.PropertyOwnerId == null ||
                db.PropertyOwners.Any(o => o.OrgId == orgId && o.Id == p.PropertyOwnerId && o.AnonymizedAt == null)));

    private async Task<FiscalDelegationState> GetProfileAsync(Guid orgId, Guid? issuerProfileId, CancellationToken ct)
    {
        var p = await Profile(orgId, issuerProfileId).AsNoTracking().SingleOrDefaultAsync(ct);
        if (p is null && issuerProfileId is not null)
            return new FiscalDelegationState(false, false, null, null);
        var vat = await VatAsync(orgId, p, ct);
        return new FiscalDelegationState(await EntitledAsync(orgId, p, ct), Effective(p, vat),
            p?.SdiDelegationGrantedAt, p?.SdiDelegationRevokedAt);
    }

    // The historical subscription belongs only to the primary issuer, never to another VAT number in the workspace.
    private Task<bool> EntitledAsync(Guid orgId, OrgFiscalIssuerProfile? p, CancellationToken ct) =>
        billing is not null && p is not null ? billing.IsActiveAsync(orgId, p.Id, ct) :
            p is { HasOwnTaxIds: true } ? Task.FromResult(false) : addon.IsActiveAsync(orgId, ct);

    private Task<string?> VatAsync(Guid orgId, OrgFiscalIssuerProfile? p, CancellationToken ct) =>
        p is { HasOwnTaxIds: true } ? Task.FromResult(p.VatNumber) :
            db.Orgs.AsNoTracking().Where(o => o.Id == orgId && o.HasPartitaIva).Select(o => o.PartitaIvaNumber).SingleOrDefaultAsync(ct);

    private static bool Effective(OrgFiscalIssuerProfile? p, string? vat) =>
        p is { SdiDelegationGrantedAt: not null, SdiDelegationRevokedAt: null, CountryCode: "IT" }
        && !string.IsNullOrWhiteSpace(vat) && p.SdiDelegationVatNumber == vat;

    public Task<FiscalDelegationState> SetAsync(Guid orgId, bool delegated, string userId, CancellationToken ct = default) =>
        SetProfileAsync(orgId, null, delegated, userId, ct);

    public Task<FiscalDelegationState> SetIssuerAsync(Guid orgId, Guid issuerProfileId, bool delegated, string userId, CancellationToken ct = default) =>
        SetProfileAsync(orgId, issuerProfileId, delegated, userId, ct);

    private async Task<FiscalDelegationState> SetProfileAsync(Guid orgId, Guid? issuerProfileId, bool delegated, string userId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.OrgFiscalRegime, orgId.ToString("N")));
        var profile = await Profile(orgId, issuerProfileId).SingleOrDefaultAsync(ct);
        if (issuerProfileId is not null && profile is null)
            throw Incomplete();
        var now = clock.GetUtcNow().UtcDateTime;
        if (delegated)
        {
            if (!await EntitledAsync(orgId, profile, ct))
                throw new DomainRuleException("fiscal_addon_required", "FiscalAddonRequired");
            var vat = await VatAsync(orgId, profile, ct);
            if (profile is null || profile.CountryCode != "IT" || string.IsNullOrWhiteSpace(vat)
                || string.IsNullOrWhiteSpace(profile.LegalName) || string.IsNullOrWhiteSpace(profile.AddressStreet)
                || string.IsNullOrWhiteSpace(profile.City) || string.IsNullOrWhiteSpace(profile.PostalCode)
                || string.IsNullOrWhiteSpace(profile.Province))
                throw Incomplete();
            if (!Effective(profile, vat))
            {
                // New grants must never re-authorize files issued with a revoked mandate, even with a fixed clock.
                if (profile.SdiDelegationGrantedAt is { } previous && now <= previous)
                    now = previous.AddMicroseconds(1);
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
            await RevokeAsync(db, profile, userId, now, vatChanged: false, ct);
        }

        await db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        return await GetProfileAsync(orgId, issuerProfileId, ct);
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

    internal static async Task RevokeAsync(AppDbContext db, OrgFiscalIssuerProfile profile, string userId, DateTime now,
        bool vatChanged, CancellationToken ct)
    {
        if (profile.SdiDelegationGrantedAt is null)
            return;
        // Pending outcomes keep their immutable operation record. Revoking the mandate only affects new submissions.
        var registrations = await db.WorkspaceSdiIssuers.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.OrgId == profile.OrgId && x.IssuerProfileId == profile.Id && x.RevokedAt == null).ToListAsync(ct);
        foreach (var registration in registrations)
        {
            registration.RevokedAt = now;
            registration.RevokedBy = userId;
        }
        if (profile.SdiDelegationRevokedAt.HasValue)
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
            await RevokeAsync(db, profile, userId, now, vatChanged: true, ct);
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
        profile.VirtualStampConfirmed = input.VirtualStampConfirmed;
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
