using System.Net.Mail;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class WorkspaceSdiAccess
{
    private static void Revoke(WorkspaceSdiIssuer issuer, string actor, DateTime now)
    {
        issuer.RevokedAt = now;
        issuer.RevokedBy = actor;
    }

    public async Task<PlatformConnection> ActivateAsync(Guid orgId, OrgType type, Guid profileId, string email, bool confirmed,
        string actor, CancellationToken ct)
    {
        if (!confirmed || !MailAddress.TryCreate(email, out var address) || address.Address != email || email.Length > 254)
            throw Invalid("confirm");
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.WorkspaceSdiSettings, Sandbox.ToString()),
            (PostgresAdvisoryLocks.Scope.WorkspaceSdiIssuer, profileId.ToString("N")),
            (PostgresAdvisoryLocks.Scope.OrgFiscalRegime, orgId.ToString("N")));
        var org = await OrganizationAsync(orgId, ct);
        var account = await Account.AsNoTracking().SingleOrDefaultAsync(ct);
        var setup = await platform.GetAsync(ct);
        if (!Open(account) || !setup.IssuerReady) return new(false, "unavailable");
        var profile = await Profiles(orgId).SingleOrDefaultAsync(p => p.Id == profileId, ct);
        if (org == null || org.OrgType != type || profile == null || Vat(org, profile) is not { } vat ||
            string.IsNullOrWhiteSpace(profile.LegalName) || profile.LegalName.Length > 200 ||
            string.IsNullOrWhiteSpace(profile.AddressStreet) || string.IsNullOrWhiteSpace(profile.PostalCode) ||
            string.IsNullOrWhiteSpace(profile.City) || string.IsNullOrWhiteSpace(profile.Province))
            return new(false, "profile_incomplete");

        var grant = await Delegation.GetIssuerAsync(orgId, profileId, ct);
        if (!grant.AddonActive || (!profile.HasOwnTaxIds && !grant.CanSubmit))
            return new(false, "authorization_required");
        var hash = VatHash(vat);
        if (vat == setup.Settings.VatNumber || await Registrations.AnyAsync(x =>
            x.VatHash == hash && (x.OrgId != orgId || x.IssuerProfileId != profileId), ct))
            return new(false, "issuer_conflict");
        var existing = await Registrations.SingleOrDefaultAsync(x => x.OrgId == orgId && x.IssuerProfileId == profileId, ct);
        if (grant.CanSubmit && existing != null && existing.CredentialVersion == account!.CredentialVersion &&
            existing.VatHash == hash && existing.GrantedAt == grant.GrantedAt) return new(true, "ok");

        // For a managed identity the explicit consent in this activation applies only to this profile.
        if (profile.HasOwnTaxIds && !grant.CanSubmit)
            grant = await Delegation.SetIssuerAsync(orgId, profileId, true, actor, ct);
        if (!grant.CanSubmit || grant.GrantedAt is not { } grantedAt) return new(false, "authorization_required");
        var response = await api.ActivateAsync(account!.Token!, Sandbox, vat, profile.LegalName, email, ct);
        if (!response.Success) return new(false, response.Error ?? "openapi_unavailable");

        if (existing != null)
        {
            Revoke(existing, actor, Now);
            await db.SaveChangesAsync(ct);
        }
        db.WorkspaceSdiIssuers.Add(new WorkspaceSdiIssuer
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            IssuerProfileId = profileId,
            Sandbox = Sandbox,
            VatHash = hash,
            CredentialVersion = account.CredentialVersion,
            GrantedAt = grantedAt,
            ActivatedAt = Now,
            ActivatedBy = actor,
        });
        await db.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
        return new(true, "ok");
    }

    public async Task RevokeAsync(Guid orgId, OrgType type, Guid profileId, string actor, CancellationToken ct)
    {
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.WorkspaceSdiIssuer, profileId.ToString("N")));
        var profile = await Profiles(orgId).SingleOrDefaultAsync(x => x.Id == profileId, ct);
        if (profile == null || (type == OrgType.Supplier && profile.HasOwnTaxIds) ||
            (await OrganizationAsync(orgId, ct))?.OrgType != type) throw Invalid("profileId");
        var current = await Registrations.SingleOrDefaultAsync(x => x.OrgId == orgId && x.IssuerProfileId == profileId, ct);
        if (current != null) Revoke(current, actor, Now);
        await Delegation.SetIssuerAsync(orgId, profileId, false, actor, ct);
        await db.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<WorkspaceIssuerSummary>> RegisteredIssuersAsync(CancellationToken ct)
    {
        var entries = await Registrations.AsNoTracking().OrderByDescending(x => x.ActivatedAt).ToListAsync(ct);
        var orgIds = entries.Select(x => x.OrgId).Distinct().ToArray();
        var orgs = await db.Orgs.AsNoTracking().Where(x => orgIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        var ids = entries.Select(x => x.IssuerProfileId).ToArray();
        var profiles = await db.OrgFiscalIssuerProfiles.AsNoTracking().IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        var (from, until) = Period();
        var counts = await Operations.Where(x => x.CreatedAt >= from && x.CreatedAt < until && x.Status != "failed")
            .GroupBy(x => new { x.OrgId, x.VatHash }).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var account = await Account.AsNoTracking().SingleOrDefaultAsync(ct);
        var result = new List<WorkspaceIssuerSummary>();
        foreach (var registration in entries)
        {
            if (!orgs.TryGetValue(registration.OrgId, out var org) || !profiles.TryGetValue(registration.IssuerProfileId, out var p)) continue;
            var vat = Vat(org, p);
            var matches = vat != null && VatHash(vat) == registration.VatHash;
            var active = matches && org.IsActive && Open(account) && registration.CredentialVersion == account!.CredentialVersion &&
                p.SdiDelegationGrantedAt == registration.GrantedAt && p.SdiDelegationRevokedAt == null &&
                await Billing.IsActiveAsync(org.Id, p.Id, ct);
            result.Add(new(registration.Id, org.Name, matches ? vat![^4..] : "", registration.ActivatedAt, active,
                counts.GetValueOrDefault(new { registration.OrgId, registration.VatHash })));
        }
        return result;
    }

    public async Task RevokeRegistrationAsync(Guid id, string actor, CancellationToken ct)
    {
        var issuer = await Registrations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (issuer == null) return;
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.WorkspaceSdiIssuer, issuer.IssuerProfileId.ToString("N")));
        var current = await Registrations.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (current == null) return;
        Revoke(current, actor, Now);
        await db.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
    }
}
