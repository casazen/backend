using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Billing.Services;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

public static class SdiDocumentQuota
{
    public const int Included = 50;
    public const int TopUpSize = 50;
    public const string TopUpKey = "sdiCreditTopUp";
    public const string VatKeyMetadata = "sdiVatKey";
    public const string Exhausted = "sdi_quota_exhausted";
    public const string Unlicensed = "sdi_vat_not_licensed";

    public sealed record Send(Guid OrgId, string VatKey, DateOnly Period, Guid DocumentId);

    public sealed record Usage(string VatNumber, DateOnly Period, int Sent, int Received, int TopUpDocuments, int IncludedDocuments = Included)
    {
        public int Remaining => Math.Max(0, IncludedDocuments + TopUpDocuments - Sent - Received);
    }

    public static int IncludedFor(Org org) => Included +
        (CommercialEntitlements.ReadPaidModules(org.CommercialPaidAddonsJson).Contains(DesignPartner.SdiPackage, StringComparer.Ordinal)
            ? DesignPartner.SdiPackageDocuments : 0);

    private sealed class Balance
    {
        public required string VatKey { get; init; }
        public int Sent { get; init; }
        public int Received { get; init; }
        public int TopUpDocuments { get; init; }
    }

    public static string? VatOf(string? input)
    {
        var vat = input?.Trim();
        if (vat?.StartsWith("IT", StringComparison.OrdinalIgnoreCase) == true)
            vat = vat[2..];
        return vat is { Length: 11 } && vat.All(char.IsAsciiDigit) ? vat : null;
    }

    // Only the issuer profile holds the VAT number. Neither the usage ledger nor Stripe need another copy.
    internal static string Key(IConfiguration config, Guid orgId, string vat)
    {
        if (config["Sdi:Quota:IndexKey"]?.Trim() is not { Length: >= 32 } key)
            throw Unavailable();
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"{orgId:N}:{vat}")));
    }

    private static DomainConflictException Unavailable() => new(Unlicensed, "SdiVatNotLicensed");

    private static Task<List<Balance>> BalancesAsync(AppDbContext db, Guid orgId, DateOnly period, CancellationToken ct) =>
        db.Database.SqlQuery<Balance>($"""
            SELECT "VatKey",
                   COALESCE(SUM("Documents") FILTER (WHERE "Kind" = 'send'), 0)::integer AS "Sent",
                   COALESCE(SUM("Documents") FILTER (WHERE "Kind" = 'receive'), 0)::integer AS "Received",
                   COALESCE(SUM("Documents") FILTER (WHERE "Kind" = 'topup'), 0)::integer AS "TopUpDocuments"
            FROM "SdiQuotaEntries" WHERE "OrgId" = {orgId} AND "Period" = {period}
            GROUP BY "VatKey" ORDER BY MIN("Sequence")
            """).ToListAsync(ct);

    private static IQueryable<OrgFiscalIssuerProfile> Profiles(AppDbContext db) =>
        db.OrgFiscalIssuerProfiles.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(p => p.CountryCode == OrgFiscalIssuerProfile.DefaultCountryCode);

    public static async Task<Usage[]> MonthAsync(AppDbContext db, IConfiguration config, Org org, DateOnly period, CancellationToken ct)
    {
        if (org.CommercialCatalog != CommercialCatalogs.Base31 || !CommercialModuleAccess.Allows(org, CommercialAddon.Sdi, config))
            return [];
        var profiles = await Profiles(db).Where(p => p.OrgId == org.Id)
            .Select(p => new { p.PropertyOwnerId, p.VatNumber }).ToListAsync(ct);
        var vats = profiles.Select(p => VatOf(p.PropertyOwnerId is null ? org.PartitaIvaNumber : p.VatNumber))
            .OfType<string>().Distinct().ToDictionary(vat => Key(config, org.Id, vat));
        var balances = await BalancesAsync(db, org.Id, period, ct);
        return balances.Take(org.CommercialVatAllowance).Where(b => vats.ContainsKey(b.VatKey))
            .Select(b => new Usage(vats[b.VatKey], period, b.Sent, b.Received, b.TopUpDocuments, IncludedFor(org))).ToArray();
    }

    // Join the document transaction through the provider call. Two different documents must not spend
    // the same last credit or claim the same last paid VAT slot. A refused submission consumes neither.
    public static async Task<Send?> BeforeSubmissionAsync(AppDbContext db, IConfiguration? config,
        SdiDocumentSubmission submission, DateTime now, CancellationToken ct)
    {
        var orgId = submission.OrgId;
        if (!await db.Orgs.AsNoTracking().AnyAsync(o => o.Id == orgId && o.CommercialCatalog == CommercialCatalogs.Base31, ct))
            return null;
        if (config is null || db.Database.CurrentTransaction is null)
            throw Unavailable();
        await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.SdiDocumentQuota, orgId.ToString("N")));
        var org = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == orgId, ct);
        if (!CommercialModuleAccess.Allows(org, CommercialAddon.Sdi, config))
            throw Unavailable();
        var profile = await Profiles(db).Where(p => p.OrgId == orgId && p.Id == submission.IssuerProfileId)
            .Select(p => new { p.PropertyOwnerId, p.VatNumber }).SingleOrDefaultAsync(ct);
        var vat = VatOf(submission.IssuerFiscalId);
        if (profile is null || vat is null || VatOf(profile.PropertyOwnerId is null ? org.PartitaIvaNumber : profile.VatNumber) != vat)
            throw Unavailable();

        var period = SdiSendUsage.PeriodOf(now);
        var key = Key(config, orgId, vat);
        var balances = await BalancesAsync(db, orgId, period, ct);
        var index = balances.FindIndex(b => b.VatKey == key);
        if ((index < 0 ? balances.Count : index) >= org.CommercialVatAllowance)
            throw Unavailable();
        if (index >= 0 && balances[index].Sent + balances[index].Received >= IncludedFor(org) + balances[index].TopUpDocuments)
            throw new DomainConflictException(Exhausted, "SdiQuotaExhausted");
        return new Send(orgId, key, period, submission.DocumentId);
    }

    public static Task<int> RecordSendAsync(AppDbContext db, Send send, CancellationToken ct) =>
        RecordAsync(db, send.OrgId, send.VatKey, send.Period, "send", send.DocumentId.ToString("N"), 1, ct);

    private static Task<int> RecordAsync(AppDbContext db, Guid orgId, string vatKey, DateOnly period,
        string kind, string reference, int documents, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "SdiQuotaEntries" ("OrgId", "Period", "VatKey", "Kind", "Reference", "Documents")
            VALUES ({orgId}, {period}, {vatKey}, {kind}, {reference}, {documents})
            ON CONFLICT ("Kind", "Reference") DO NOTHING
            """, ct);

    public static async Task<bool> RecordReceiptAsync(AppDbContext db, IConfiguration config, SdiReceipt receipt, CancellationToken ct)
    {
        if (VatOf(receipt.RecipientVat) is not { } vat || receipt.Documents <= 0)
            return false;
        // The provider confirms the recipient's VAT. Never use a workspace id from a notification,
        // or guess a workspace when two delegated issuers have the same number.
        var profiles = Profiles(db);
        var candidates = db.Orgs.IgnoreQueryFilters().Where(o => o.CommercialCatalog == CommercialCatalogs.Base31 &&
            o.CommercialVatAllowance > 0 && o.CommercialPaymentConfirmed &&
            profiles.Any(p => p.OrgId == o.Id && p.PropertyOwnerId == null &&
                p.SdiDelegationGrantedAt != null && p.SdiDelegationRevokedAt == null));
        if (config.GetValue<bool>("Features:SdiChannelChoice"))
            candidates = candidates.Where(o => o.SdiChannel == SdiChannel.CasaZen);
        var eligible = await CommercialModuleAccess.EligibleIdsAsync(candidates, CommercialAddon.Sdi, config, ct);
        var issuers = await (from p in Profiles(db)
                             join o in db.Orgs.AsNoTracking() on p.OrgId equals o.Id
                             where eligible.Contains(p.OrgId)
                             select new { p.OrgId, p.PropertyOwnerId, p.VatNumber, o.PartitaIvaNumber }).ToListAsync(ct);
        var matches = issuers.Where(p => VatOf(p.PropertyOwnerId is null ? p.PartitaIvaNumber : p.VatNumber) == vat)
            .Select(p => p.OrgId).Distinct().Take(2).ToArray();
        if (matches.Length != 1)
            return false;

        var orgId = matches[0];
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.SdiDocumentQuota, orgId.ToString("N")));
        await RecordAsync(db, orgId, Key(config, orgId, vat), SdiSendUsage.PeriodOf(receipt.ReceivedAt),
            "receive", receipt.Reference, receipt.Documents, ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return true;
    }

    public static async Task<bool> ApplyTopUpAsync(AppDbContext db, Stripe.Checkout.Session session, CancellationToken ct)
    {
        if (session.Mode != "payment" || session.PaymentStatus != "paid" || session.Currency != Base31Offer.StripeCurrency ||
            session.AmountSubtotal != Base31Offer.Monthly("sdi-topup") * 100 || session.AmountTotal is null || session.AmountTotal < session.AmountSubtotal ||
            string.IsNullOrWhiteSpace(session.CustomerId) || string.IsNullOrWhiteSpace(session.Id) ||
            !Guid.TryParse(session.Metadata?.GetValueOrDefault(TopUpKey), out var orgId) ||
            session.Metadata?.GetValueOrDefault(VatKeyMetadata) is not { Length: 64 } vatKey ||
            !await db.Orgs.IgnoreQueryFilters().AnyAsync(o => o.Id == orgId && o.CommercialCatalog == CommercialCatalogs.Base31 &&
                o.StripeCustomerId == session.CustomerId, ct))
            return false;

        var period = SdiSendUsage.PeriodOf(DateTime.UtcNow);
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "SdiQuotaEntries" ("OrgId", "Period", "VatKey", "Kind", "Reference", "Documents")
            SELECT {orgId}, {period}, {vatKey}, 'topup', {session.Id}, {TopUpSize}
            WHERE EXISTS (SELECT 1 FROM "SdiQuotaEntries" WHERE "OrgId" = {orgId} AND "VatKey" = {vatKey})
            ON CONFLICT ("Kind", "Reference") DO NOTHING
            """, ct) == 1;
    }
}
