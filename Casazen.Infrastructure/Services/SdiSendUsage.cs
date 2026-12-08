using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The sends of the SDI add-on (DEC-GEN-91): each document the channel accepts counts once, in the UTC month of the send. The first
/// <see cref="IncludedMonthlySends"/> of a month are in the add-on; the rest are billed apart.
/// </summary>
public static class SdiSendUsage
{
    public const int DefaultIncludedMonthlySends = 1_000;

    public sealed record Month(DateOnly Period, int Sent, int Included)
    {
        public int Excess => Math.Max(0, Sent - Included);
    }

    public static int IncludedMonthlySends(IConfiguration configuration) =>
        configuration.GetValue<int?>("Billing:Sdi:IncludedMonthlySends") is int v and >= 0 ? v : DefaultIncludedMonthlySends;

    public static DateOnly PeriodOf(DateTime utc) => new(utc.Year, utc.Month, 1);

    public static Task<int> RecordAsync(AppDbContext db, Guid orgId, Guid documentId, DateTime sentAt, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "SdiSends" ("DocumentId", "OrgId", "Period", "SentAt") VALUES ({documentId}, {orgId}, {PeriodOf(sentAt)}, {sentAt})
            ON CONFLICT ("DocumentId") DO NOTHING
            """, ct);

    public static async Task<Month> MonthAsync(AppDbContext db, IConfiguration configuration, Guid orgId, DateOnly period, CancellationToken ct)
    {
        var sent = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::integer AS "Value" FROM "SdiSends" WHERE "OrgId" = {orgId} AND "Period" = {period}
            """).SingleAsync(ct);
        return new Month(period, sent, IncludedMonthlySends(configuration));
    }
}
