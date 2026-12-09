using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Jobs;

// Meta names only the app-scoped id of the person, in no org, so the rows are found across tenants. Posts stay: they are the org's own content.
public sealed class MetaUserDataDeletionJob(AppDbContext db, TimeProvider clock, ILogger<MetaUserDataDeletionJob> logger)
{
    public const string Deauthorized = "meta_deauthorized";

    // The person removed CasaZen on Facebook: the token is useless from now on, so it is dropped and the host is asked to connect again.
    public async Task DeauthorizeAsync(string externalUserId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var connections = await db.MarketingSocialConnections.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(c => c.ExternalUserId == externalUserId).ToListAsync(ct);
        foreach (var connection in connections)
        {
            connection.ReconnectRequiredAt ??= now;
            connection.LastError = Deauthorized;
            connection.ProfileKey = string.Empty;
        }

        await db.MarketingSocialLinkSessions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(s => s.ExternalUserId == externalUserId).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Meta deauthorization: {Count} connection(s) marked to connect again", connections.Count);
    }

    public async Task DeleteAsync(Guid requestId, string externalUserId, CancellationToken ct)
    {
        var removed = await db.MarketingSocialConnections.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(c => c.ExternalUserId == externalUserId).ExecuteDeleteAsync(ct);
        await db.MarketingSocialLinkSessions.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(s => s.ExternalUserId == externalUserId).ExecuteDeleteAsync(ct);
        var request = await db.MetaDataDeletionRequests.SingleOrDefaultAsync(r => r.Id == requestId, ct);
        if (request is not null)
        {
            request.CompletedAt = clock.GetUtcNow().UtcDateTime;
            request.ConnectionsRemoved = removed;
            await db.SaveChangesAsync(ct);
        }

        logger.LogInformation("Meta data deletion {RequestId}: {Count} connection(s) removed", requestId, removed);
    }
}
