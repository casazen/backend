using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

public static class SdiSendUsage
{
    public const int DefaultIncludedMonthlySends = 50;
    public const int TopUpSize = 50;
    public const int TopUpCents = 1290;
    public const decimal MonthlyPrice = 16.90m;

    public sealed record Month(DateOnly Period, int Sent, int Received, int Included, int TopUpCredits)
    {
        public int Remaining => Math.Max(0, Included + TopUpCredits - Sent - Received);
        public int Excess => Math.Max(0, Sent + Received - Included - TopUpCredits);
    }

    public static bool Enabled(IConfiguration configuration) => configuration.GetValue<bool>("Features:SdiSendMetering");

    public static int IncludedMonthlySends(IConfiguration configuration) =>
        configuration.GetValue<int?>("Billing:Sdi:IncludedMonthlySends") is int v and >= 0 ? v : DefaultIncludedMonthlySends;

    public static DateOnly PeriodOf(DateTime utc)
    {
        var day = RomeCalendar.DateInRome(utc);
        return new(day.Year, day.Month, 1);
    }

    internal static string? VatHash(string? vat)
    {
        var number = vat?.Trim().ToUpperInvariant();
        if (number?.StartsWith("IT", StringComparison.Ordinal) == true) number = number[2..];
        return number is { Length: 11 } && number.All(char.IsAsciiDigit)
            ? Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes("IT" + number))) : null;
    }

    public static async Task<Month> MonthAsync(AppDbContext db, IConfiguration configuration, Guid orgId, DateOnly period, CancellationToken ct)
    {
        var vat = await db.Orgs.AsNoTracking().Where(o => o.Id == orgId && o.HasPartitaIva).Select(o => o.PartitaIvaNumber).SingleOrDefaultAsync(ct);
        var included = IncludedMonthlySends(configuration);
        return VatHash(vat) is { } hash ? await ReadAsync(db, hash, period, included, ct) : new(period, 0, 0, included, 0);
    }

    private sealed class Usage
    {
        public required string VatHash { get; set; }
        public DateOnly Period { get; set; }
        public int Sent { get; set; }
        public int Received { get; set; }
        public int Credits { get; set; }
    }

    internal static async Task<Month> ReadAsync(AppDbContext db, string hash, DateOnly period, int included, CancellationToken ct)
    {
        var balances = await ReadManyAsync(db, [hash], period, included, ct);
        return balances.GetValueOrDefault(hash) ?? new Month(period, 0, 0, included, 0);
    }

    internal static async Task<Dictionary<string, Month>> ReadManyAsync(AppDbContext db, string[] hashes,
        DateOnly period, int included, CancellationToken ct)
    {
        if (hashes.Length == 0) return [];
        var months = await db.Database.SqlQuery<Usage>($"""
            SELECT "VatHash", "Period", count(*) FILTER (WHERE "Kind"='sent')::int AS "Sent",
              COALESCE(sum("Units") FILTER (WHERE "Kind"='received'),0)::int AS "Received",
              COALESCE(sum("Units") FILTER (WHERE "Kind"='topup'),0)::int AS "Credits"
            FROM "SdiQuotaEvents" WHERE "VatHash" = ANY({hashes}) AND "Period" <= {period}
            GROUP BY "VatHash", "Period" ORDER BY "Period"
            """).ToListAsync(ct);
        return months.GroupBy(m => m.VatHash).ToDictionary(g => g.Key, g => Balance(g, period, included));
    }

    private static Month Balance(IEnumerable<Usage> months, DateOnly period, int included)
    {
        // Only purchased units carry over. Passive receipts beyond the balance never create a bill or a debt.
        var credits = 0;
        foreach (var row in months)
        {
            credits += row.Credits;
            if (row.Period == period) return new(period, row.Sent, row.Received, included, credits);
            credits = Math.Max(0, credits - Math.Max(0, row.Sent + row.Received - included));
        }
        return new(period, 0, 0, included, credits);
    }

    public static async Task<SdiSubmissionResult> SubmitAsync(AppDbContext db, ISdiEInvoiceProvider channel,
        SdiDocumentSubmission submission, DateTime now, int included, CancellationToken ct, bool supplier = false)
    {
        var hash = VatHash(submission.IssuerFiscalId) ?? throw new DomainRuleException("fiscal_delegation_required", "FiscalDelegationRequired");
        var key = $"sent:{submission.DocumentId:N}";
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.SdiQuota, hash));
        var month = await ReadAsync(db, hash, PeriodOf(now), included, ct);
        if (month.Remaining == 0 && !await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM "SdiQuotaEvents" WHERE "VatHash"={hash} AND "EventKey"={key}
            """).AnyAsync(ct))
            throw new DomainRuleException("sdi_quota_exhausted", "SdiQuotaExhausted");
        var answer = await channel.SubmitDocumentAsync(submission, ct);
        var accepted = answer.Accepted && !string.IsNullOrWhiteSpace(answer.TransmissionId);
        // Supplier documents do not have a FiscalDocument FK for the host's SdiSubmissionAttempts.
        if (supplier)
            await RecordAsync(db, submission.OrgId, hash, $"attempt:{Guid.NewGuid():N}", accepted ? "attempt_ok" : "attempt_failed", 1, now, ct);
        if (accepted)
            await RecordAsync(db, submission.OrgId, hash, key, "sent", 1, now, ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return answer;
    }

    internal static Task<int> RecordAsync(AppDbContext db, Guid orgId, string hash, string key, string kind, int units,
        DateTime now, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "SdiQuotaEvents" ("EventKey","VatHash","OrgId","Period","Kind","Units","OccurredAt")
            VALUES ({key},{hash},{orgId},{PeriodOf(now)},{kind},{units},{now})
            ON CONFLICT ("EventKey") DO NOTHING
            """, ct);

    public static async Task RecordReceiptAsync(AppDbContext db, string vat, string providerId, DateTime receivedAt, CancellationToken ct, int documents = 1)
    {
        if (documents < 1 || VatHash(vat) is not { } hash) return;
        var normalized = vat.Trim().ToUpperInvariant();
        if (normalized.StartsWith("IT", StringComparison.Ordinal)) normalized = normalized[2..];
        var orgId = await db.Orgs.AsNoTracking().Where(o => o.HasPartitaIva &&
            (o.PartitaIvaNumber == normalized || o.PartitaIvaNumber == "IT" + normalized))
            .OrderBy(o => o.Id).Select(o => (Guid?)o.Id).FirstOrDefaultAsync(ct);
        if (orgId is null) return;
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct, (PostgresAdvisoryLocks.Scope.SdiQuota, hash));
        await RecordAsync(db, orgId.Value, hash, $"received:{hash}:{providerId}", "received", documents, receivedAt, ct);
        if (tx is not null) await tx.CommitAsync(ct);
    }
}
