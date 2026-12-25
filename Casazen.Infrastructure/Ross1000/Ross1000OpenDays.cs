using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Ross1000;

/// <summary>A day sent to the region that is not accepted: refused, taken in part, or without an answer.</summary>
public sealed record Ross1000OpenDay(Guid PropertyId, DateOnly Day, string State);

public static class Ross1000OpenDays
{
    // A send still under way after this long got no answer: the process that made it is gone.
    internal static readonly TimeSpan SendingFor = TimeSpan.FromHours(1);

    public static async Task<IReadOnlyList<Ross1000OpenDay>> ReadAsync(AppDbContext db, Guid orgId, DateOnly from, DateOnly to, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!db.Database.IsNpgsql())
            return [];

        var abandoned = now - SendingFor;
        return await db.Database.SqlQuery<Ross1000OpenDay>($"""
            SELECT d."PropertyId", d."Day", CASE WHEN d."State" = 'sending' THEN 'unknown' ELSE d."State" END AS "State"
            FROM "Ross1000Days" d
            LEFT JOIN "PropertyIstatCredentials" c ON c."PropertyId" = d."PropertyId"
            WHERE d."OrgId" = {orgId} AND d."Day" >= {from} AND d."Day" <= {to}
              AND (d."State" IN ('rejected', 'partial', 'unknown', {Ross1000States.ReceiptDiffers}, {Ross1000States.ReceiptMissing})
                OR (d."State" = 'sending' AND d."UpdatedAt" < {abandoned})
                OR (d."State" = 'credentials_rejected' AND (c."UpdatedAt" IS NULL OR c."UpdatedAt" <= d."UpdatedAt")))
            ORDER BY d."PropertyId", d."Day"
            """).ToListAsync(ct);
    }
}
