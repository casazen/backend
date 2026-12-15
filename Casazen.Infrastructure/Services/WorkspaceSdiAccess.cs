using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed record WorkspaceSdiProfile(Guid ProfileId, string Name, string Vat, bool Owner, bool Delegated,
    bool Active, int Used, int Included, int Extra, int Remaining);
public sealed record WorkspaceSdiState(bool Available, bool Sandbox, bool AddonActive, bool Delegated,
    IReadOnlyList<WorkspaceSdiProfile> Issuers, decimal TopUpPrice, int TopUpDocuments);
public sealed record WorkspaceIssuerSummary(Guid Id, string OrgName, string VatSuffix, DateTime ActivatedAt, bool Active, int Used);

public sealed partial class WorkspaceSdiAccess
{
    // Match subscriptions and registrations without copying the tax identity into operational tables.
    public static string VatHash(string vat) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(PlatformInvoiceXml.IssuerVat(vat) ?? throw Invalid("vat"))));

    private IQueryable<OrgFiscalIssuerProfile> Profiles(Guid orgId) =>
        db.OrgFiscalIssuerProfiles.AsNoTracking().IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(x => x.OrgId == orgId && x.CountryCode == "IT" &&
                (x.PropertyOwnerId == null || db.PropertyOwners.Any(p => p.OrgId == orgId && p.Id == x.PropertyOwnerId && p.AnonymizedAt == null)));

    private Task<Org?> OrganizationAsync(Guid orgId, CancellationToken ct) => db.Orgs.AsNoTracking()
        .SingleOrDefaultAsync(x => x.Id == orgId && x.IsActive && (x.OrgType == OrgType.Host || x.OrgType == OrgType.Supplier), ct);

    private static string? Vat(Org org, OrgFiscalIssuerProfile profile)
    {
        if (profile.OrgId != org.Id || (org.OrgType == OrgType.Supplier && profile.HasOwnTaxIds)) return null;
        var vat = PlatformInvoiceXml.IssuerVat(profile.HasOwnTaxIds ? profile.VatNumber : org.HasPartitaIva ? org.PartitaIvaNumber : null);
        return vat is not null and not "00000000000" && ItalianFiscalCode.IsValidNumericCode(vat) ? vat : null;
    }

    private async Task<int> UsedAsync(Guid orgId, string hash, CancellationToken ct)
    {
        var (from, until) = Period();
        return await Operations.CountAsync(x => x.OrgId == orgId && x.VatHash == hash && x.Status != "failed"
            && x.CreatedAt >= from && x.CreatedAt < until, ct);
    }

    private async Task<int> IncludedAsync(Org org, Guid profileId, string hash, int defaultAmount, CancellationToken ct)
    {
        var orgId = org.Id;
        if (org.OrgType == OrgType.Supplier && FiscalAddonService.SupplierLimit(org) is > 0 and var included)
            return included;
        var now = Now;
        return await Purchases.Where(x => x.OrgId == orgId && x.IssuerProfileId == profileId && x.VatHash == hash
                && x.CustomerId == org.StripeCustomerId && x.Kind == "subscription" && x.Status == "active" && x.CurrentPeriodEnd > now && x.PaidAt != null)
            .OrderByDescending(x => x.PaidAt).Select(x => (int?)x.Documents).FirstOrDefaultAsync(ct) ?? defaultAmount;
    }

    private async Task<bool> RegisteredAsync(Guid orgId, Guid profileId, string hash, Guid credentials,
        FiscalDelegationState grant, CancellationToken ct) =>
        grant.CanSubmit && await Registrations.AnyAsync(x => x.OrgId == orgId && x.IssuerProfileId == profileId &&
            x.VatHash == hash && x.CredentialVersion == credentials && x.GrantedAt == grant.GrantedAt, ct);

    public async Task<WorkspaceSdiState> DescribeAsync(Guid orgId, OrgType type, CancellationToken ct)
    {
        var org = await OrganizationAsync(orgId, ct);
        if (org == null || org.OrgType != type) throw Invalid("workspace");
        var row = await Account.AsNoTracking().SingleOrDefaultAsync(ct) ?? new WorkspaceSdiConfiguration { Sandbox = Sandbox };
        var setup = await platform.GetAsync(ct);
        var available = Open(row) && setup.IssuerReady;
        var profiles = await Profiles(orgId).OrderBy(x => x.PropertyOwnerId != null).ThenBy(x => x.IsAdditionalEntity)
            .ThenBy(x => x.Id).ToListAsync(ct);
        var issuers = new List<WorkspaceSdiProfile>();
        foreach (var profile in profiles)
        {
            if (Vat(org, profile) is not { } vat) continue;
            var grant = await Delegation.GetIssuerAsync(orgId, profile.Id, ct);
            var hash = VatHash(vat);
            var active = available && vat != setup.Settings.VatNumber &&
                await RegisteredAsync(orgId, profile.Id, hash, row.CredentialVersion, grant, ct);
            var used = await UsedAsync(orgId, hash, ct);
            var included = grant.AddonActive ? await IncludedAsync(org, profile.Id, hash, row.MonthlyDocuments, ct) : 0;
            var extra = grant.AddonActive ? await Billing.ExtrasAsync(orgId, profile.Id, ct) : 0;
            issuers.Add(new(profile.Id, profile.LegalName ?? org.Name, vat, profile.HasOwnTaxIds, grant.Delegated, active,
                used, included, extra, Math.Max(0, included + extra - used)));
        }
        var primary = issuers.FirstOrDefault(x => !x.Owner);
        return new(available, Sandbox, primary?.Included > 0, primary?.Delegated == true, issuers, row.TopUpPrice, row.TopUpDocuments);
    }

    public async Task<bool> ReadyAsync(Guid orgId, CancellationToken ct) =>
        await OrganizationAsync(orgId, ct) != null && await IsAvailableAsync(ct);

    public async Task<bool> IsIssuerActiveAsync(Guid orgId, Guid issuerProfileId, CancellationToken ct) =>
        await ResolveAsync(orgId, issuerProfileId, null, ct) != null;

    private async Task<WorkspaceSdiPermit?> ResolveAsync(Guid orgId, Guid profileId, string? invoiceVat, CancellationToken ct)
    {
        var row = await Account.AsNoTracking().SingleOrDefaultAsync(ct);
        if (!Open(row)) return null;
        var org = await OrganizationAsync(orgId, ct);
        var profile = await Profiles(orgId).SingleOrDefaultAsync(x => x.Id == profileId, ct);
        if (org == null || profile == null || Vat(org, profile) is not { } vat ||
            (invoiceVat != null && (PlatformInvoiceXml.IssuerVat(invoiceVat) != vat ||
                (org.OrgType == OrgType.Host && org.SdiChannel != SdiChannel.CasaZen)))) return null;
        var setup = await platform.GetAsync(ct);
        if (!setup.IssuerReady || vat == setup.Settings.VatNumber) return null;
        var grant = await Delegation.GetIssuerAsync(orgId, profileId, ct);
        return await RegisteredAsync(orgId, profileId, VatHash(vat), row!.CredentialVersion, grant, ct)
            ? new(row.Token!, Sandbox) : null;
    }

    public Task<WorkspaceSdiPermit?> PermitAsync(SdiDocumentSubmission submission, CancellationToken ct) =>
        ResolveAsync(submission.OrgId, submission.IssuerProfileId, submission.IssuerFiscalId, ct);

    public async Task<WorkspaceSdiPermit?> PollAsync(bool sandbox, CancellationToken ct)
    {
        if (sandbox != Sandbox) return null;
        // Switching off sales and dispatch must not stop retrieval of outstanding outcomes.
        var token = await Account.AsNoTracking().Select(x => x.Token).SingleOrDefaultAsync(ct);
        return string.IsNullOrEmpty(token) ? null : new(token, Sandbox);
    }

    public async Task<bool> HasQuotaAsync(Guid orgId, Guid issuerProfileId, CancellationToken ct)
    {
        var org = await OrganizationAsync(orgId, ct);
        var profile = await Profiles(orgId).SingleOrDefaultAsync(x => x.Id == issuerProfileId, ct);
        if (org == null || profile == null || Vat(org, profile) is not { } vat || !await Billing.IsActiveAsync(orgId, issuerProfileId, ct))
            return false;
        var hash = VatHash(vat);
        var monthly = await Account.Select(x => x.MonthlyDocuments).SingleOrDefaultAsync(ct);
        var included = await IncludedAsync(org, issuerProfileId, hash, monthly, ct);
        var extra = await Billing.ExtrasAsync(orgId, issuerProfileId, ct);
        return await UsedAsync(orgId, hash, ct) < included + extra;
    }

    // A verified legacy receipt consumes one unit per document, even at zero. Never count delivery notifications.
    public async Task RecordReceiptAsync(string vat, string identifier, DateTime receivedAt, int documents, CancellationToken ct)
    {
        if (documents < 1 || string.IsNullOrWhiteSpace(identifier) || PlatformInvoiceXml.IssuerVat(vat) == null) return;
        var hash = VatHash(vat);
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.WorkspaceSdiQuota, hash));
        var issuer = await Registrations.SingleOrDefaultAsync(i => i.VatHash == hash && i.ActivatedAt <= receivedAt, ct);
        if (issuer == null) return;
        var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes($"sdi-receipt:{Sandbox}:{hash}:{identifier}"));
        var digest = Convert.ToHexString(fingerprint);
        var counted = await Operations.CountAsync(x => x.OrgId == issuer.OrgId && x.VatHash == hash &&
            x.Status == "received" && x.XmlHash == digest, ct);
        for (var index = counted; index < documents; index++)
        {
            var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{digest}:{index}"));
            db.WorkspaceSdiOperations.Add(new WorkspaceSdiOperation
            {
                DocumentId = new Guid(key.AsSpan(0, 16)),
                OrgId = issuer.OrgId,
                IssuerProfileId = issuer.IssuerProfileId,
                Sandbox = Sandbox,
                VatHash = hash,
                XmlHash = digest,
                Status = "received",
                CreatedAt = receivedAt,
                UpdatedAt = Now,
            });
        }
        await db.SaveChangesAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
    }

    public async Task<bool> ReserveAsync(SdiDocumentSubmission submission, CancellationToken ct)
    {
        // The provider inserts its durable operation before committing the caller's transaction.
        if (db.Database.IsNpgsql() && db.Database.CurrentTransaction == null) return false;
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.WorkspaceSdiQuota, VatHash(submission.IssuerFiscalId)));
        return await HasQuotaAsync(submission.OrgId, submission.IssuerProfileId, ct);
    }
}
