using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public sealed class TrustedSupplierService(
    AppDbContext db,
    ISupplierService supplierService,
    IActivityLog activityLog,
    IFeatureFlags featureFlags,
    ILogger<TrustedSupplierService> logger) : ITrustedSupplierService
{
    private const int EmailMaxLength = 255;

    public async Task<InviteSupplierResult> InviteSupplierAsync(Guid orgId, InviteSupplierRequest request, string actorUserId)
    {
        var email = request.Email?.Trim() ?? string.Empty;
        if (email.Length == 0 || email.Length > EmailMaxLength || !new EmailAddressAttribute().IsValid(email))
            throw new DomainRuleException("trusted_supplier_invite_email_invalid", "TrustedSupplierInviteEmailInvalid");

        if (request.DelegatedAccess)
            EnsureDelegationAvailable();

        var propertyIds = (request.PropertyIds ?? []).Distinct().ToList();
        if (propertyIds.Count > 0
            && await db.Properties.CountAsync(p => p.OrgId == orgId && propertyIds.Contains(p.Id)) != propertyIds.Count)
            throw new DomainRuleException("trusted_supplier_property_invalid", "TrustedSupplierPropertyInvalid");

        var normalized = SupplierProfileEmailIndex.Normalize(email);
        var alreadyTrusted = await db.TrustedSuppliers
            .Where(ts => ts.OrgId == orgId)
            .Join(db.SupplierProfiles, ts => ts.SupplierOrgId, sp => sp.OrgId, (ts, sp) => sp.Email)
            .AnyAsync(profileEmail => profileEmail.Trim().ToLower() == normalized);
        if (alreadyTrusted)
            throw new DomainConflictException("trusted_supplier_already_added", "TrustedSupplierAlreadyAdded");

        var invite = await supplierService.CreateTrustedSupplierInviteAsync(orgId, email, propertyIds, identity: new(request.VatNumber, request.FiscalCode, request.Phone));
        if (request.DelegatedAccess)
        {
            var record = await db.SupplierInviteRecords.FirstAsync(i => i.Id == invite.InviteId);
            record.DelegatedAccessRequested = true;
            await db.SaveChangesAsync();
        }

        logger.LogInformation(
            "Trusted supplier invite {InviteId} of org {OrgId} created by {Actor}", invite.InviteId, orgId, actorUserId);
        return new InviteSupplierResult(invite.InviteId, invite.ExpiresAt);
    }

    public async Task<List<TrustedSupplierSummary>> GetTrustedSuppliersAsync(Guid orgId)
    {
        return await db.TrustedSuppliers
            .Where(ts => ts.OrgId == orgId)
            .OrderBy(ts => ts.Priority)
            .ThenBy(ts => ts.CreatedAt)
            .Select(ts => new TrustedSupplierSummary(ts.Id, ts.OrgId, ts.SupplierOrgId, ts.AssignedPropertyIds,
                ts.Priority, ts.VisibleInMarketplace, ts.CreatedAt,
                db.SupplierProfiles.Where(p => p.OrgId == ts.SupplierOrgId).Select(p => p.LegalName).FirstOrDefault(),
                db.GuestSupplierOffers.Where(o => o.HostOrgId == ts.OrgId && o.SupplierOrgId == ts.SupplierOrgId)
                    .OrderBy(o => o.Id).Select(o => (bool?)o.HostOrigin).FirstOrDefault()
                ?? ts.HostOrigin ?? !db.SupplierProfiles.Any(p => p.OrgId == ts.SupplierOrgId &&
                    (p.GuestPortalMarketplaceFirstPublishedAt <= ts.CreatedAt ||
                     (p.GuestPortalMarketplaceFirstPublishedAt == null && p.GuestPortalMarketplaceEnabled))),
                ts.AutoAcceptEnabled ?? true,
                ts.DelegatedAccessEnabled))
            .ToListAsync();
    }

    public async Task UpdateMarketplaceVisibilityAsync(Guid orgId, Guid trustedSupplierId, bool visible, string actorUserId)
    {
        var trustedSupplier = await db.TrustedSuppliers
            .FirstOrDefaultAsync(ts => ts.Id == trustedSupplierId && ts.OrgId == orgId);

        if (trustedSupplier == null)
        {
            throw new NotFoundException($"Trusted supplier {trustedSupplierId} not found for org {orgId}")
            {
                Code = "trusted_supplier_not_found",
                MessageKey = "TrustedSupplierNotFound"
            };
        }

        trustedSupplier.VisibleInMarketplace = visible;
        await db.SaveChangesAsync();

        logger.LogInformation(
            "Trusted supplier marketplace visibility updated: Id={Id} Visible={Visible} Actor={Actor}",
            trustedSupplierId, visible, actorUserId);
    }

    public async Task UpdateAutoAcceptAsync(Guid orgId, Guid trustedSupplierId, bool enabled, CancellationToken cancellationToken)
    {
        var relations = db.TrustedSuppliers.Where(ts => ts.Id == trustedSupplierId && ts.OrgId == orgId);
        var supplierOrgId = await relations.Select(ts => (Guid?)ts.SupplierOrgId).FirstOrDefaultAsync(cancellationToken);
        await using var transaction = supplierOrgId is { } supplierId
            ? await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, cancellationToken,
                PostgresAdvisoryLocks.TrustedSupplierRelation(orgId, supplierId))
            : null;
        var activeRelations = await db.TrustedSuppliers
            .Where(ts => ts.OrgId == orgId && ts.SupplierOrgId == supplierOrgId)
            .ToListAsync(cancellationToken);
        if (!activeRelations.Any(ts => ts.Id == trustedSupplierId))
        {
            throw new NotFoundException($"Trusted supplier {trustedSupplierId} not found for org {orgId}")
            {
                Code = "trusted_supplier_not_found",
                MessageKey = "TrustedSupplierNotFound"
            };
        }

        foreach (var relation in activeRelations)
            relation.AutoAcceptEnabled = enabled;
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
    }

    public async Task UpdateDelegatedAccessAsync(
        Guid orgId, Guid trustedSupplierId, bool enabled, string actorUserId, CancellationToken cancellationToken)
    {
        EnsureDelegationAvailable();
        var supplierOrgId = await db.TrustedSuppliers.Where(ts => ts.Id == trustedSupplierId && ts.OrgId == orgId)
            .Select(ts => (Guid?)ts.SupplierOrgId).FirstOrDefaultAsync(cancellationToken);
        if (supplierOrgId is not { } supplierId)
            throw TrustedSupplierNotFound(orgId, trustedSupplierId);

        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, cancellationToken,
            PostgresAdvisoryLocks.TrustedSupplierRelation(orgId, supplierId));
        var activeRelations = await db.TrustedSuppliers
            .Where(ts => ts.OrgId == orgId && ts.SupplierOrgId == supplierId)
            .ToListAsync(cancellationToken);
        if (!activeRelations.Any(ts => ts.Id == trustedSupplierId))
            throw TrustedSupplierNotFound(orgId, trustedSupplierId);

        var changedAt = DateTime.UtcNow;
        foreach (var relation in activeRelations.Where(ts => ts.DelegatedAccessEnabled != enabled))
        {
            relation.DelegatedAccessEnabled = enabled;
            relation.DelegatedAccessChangedAt = changedAt;
        }
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        logger.LogInformation(
            "Trusted supplier delegated access changed: Id={Id} OrgId={OrgId} SupplierOrgId={SupplierOrgId} Enabled={Enabled} Actor={Actor}",
            trustedSupplierId, orgId, supplierId, enabled, actorUserId);
    }

    private void EnsureDelegationAvailable()
    {
        if (!featureFlags.IsEnabled(FeatureFlags.SupplierDelegatedAccess))
            throw new DomainRuleException(SupplierDelegation.UnavailableCode, "SupplierDelegationUnavailable");
    }

    private static NotFoundException TrustedSupplierNotFound(Guid orgId, Guid trustedSupplierId) =>
        new($"Trusted supplier {trustedSupplierId} not found for org {orgId}")
        {
            Code = "trusted_supplier_not_found",
            MessageKey = "TrustedSupplierNotFound"
        };

    public async Task RemoveTrustedSupplierAsync(Guid orgId, Guid trustedSupplierId, string actorUserId)
    {
        var supplierOrgId = await db.TrustedSuppliers.Where(ts => ts.Id == trustedSupplierId && ts.OrgId == orgId)
            .Select(ts => (Guid?)ts.SupplierOrgId).FirstOrDefaultAsync();
        await using var transaction = supplierOrgId is { } supplierId
            ? await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, CancellationToken.None,
                PostgresAdvisoryLocks.TrustedSupplierRelation(orgId, supplierId))
            : null;
        var activeRelations = await db.TrustedSuppliers
            .Where(ts => ts.OrgId == orgId && ts.SupplierOrgId == supplierOrgId).ToListAsync();

        if (!activeRelations.Any(ts => ts.Id == trustedSupplierId))
        {
            throw new NotFoundException($"Trusted supplier {trustedSupplierId} not found for org {orgId}")
            {
                Code = "trusted_supplier_not_found",
                MessageKey = "TrustedSupplierNotFound"
            };
        }

        var removedAt = DateTime.UtcNow;
        foreach (var relation in activeRelations)
            relation.RemovedAt = removedAt;
        var privateOffers = await db.GuestSupplierOffers.Where(o => o.HostOrgId == orgId &&
            o.SupplierOrgId == supplierOrgId && o.HostOrigin).ToListAsync();
        foreach (var offer in privateOffers)
        {
            offer.Enabled = false;
            offer.Accepted = false;
        }
        activityLog.Record(OrgActivity.Of(
            orgId,
            OrgActivityType.TrustedSupplierRemoved,
            actorUserId,
            supplierOrgId.ToString()));

        await db.SaveChangesAsync();
        if (transaction is not null)
            await transaction.CommitAsync();

        logger.LogInformation(
            "Trusted supplier removed: Id={Id} SupplierOrgId={SupplierOrgId} Actor={Actor}",
            trustedSupplierId, supplierOrgId, actorUserId);
    }
}
