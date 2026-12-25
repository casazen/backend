using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Portals;

public sealed class PortalHolderExit(AppDbContext db, IBackgroundJobClient jobs, TimeProvider clock, ILogger<PortalHolderExit> logger) : IPortalHolderExit
{
    // The flows that wait look at the connection again: by then the exit is saved.
    private static readonly TimeSpan AfterTheExit = TimeSpan.FromMinutes(1);

    public async Task<int> WithdrawAsync(Guid orgId, string userId, CancellationToken ct)
    {
        var connections = await db.PortalConnections.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .Where(row => row.OrgId == orgId && row.HolderUserId == userId && row.Status != PortalConnectionStatus.Revoked
                          && (row.AccessKind == PortalAccessKind.SpidAutomatic || row.AccessKind == PortalAccessKind.Assisted))
            .ToListAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var connection in connections)
        {
            // Written at once, whatever a browser is saving on the same row: its next change finds the connection closed.
            await db.PortalConnections.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(row => row.OrgId == orgId && row.Id == connection.Id)
                .ExecuteUpdateAsync(
                    row => row
                        .SetProperty(c => c.Status, PortalConnectionStatus.Revoked)
                        .SetProperty(c => c.SecretCipher, (string?)null)
                        .SetProperty(c => c.SessionCipher, (string?)null)
                        .SetProperty(c => c.SessionExpiresAt, (DateTime?)null)
                        .SetProperty(c => c.ConsentAt, (DateTime?)null)
                        .SetProperty(c => c.ConsentTextVersion, (string?)null)
                        .SetProperty(c => c.LastErrorCode, (string?)null)
                        .SetProperty(c => c.NextNeededAt, (DateTime?)null)
                        .SetProperty(c => c.UpdatedAt, now),
                    ct);
            PortalConsentRegister.Write(db, connection, PortalConsentGiven.Of(connection), null, null, now);
            db.PortalAccessLogs.Add(new PortalAccessLog
            {
                OrgId = orgId,
                ConnectionId = connection.Id,
                Kind = PortalAccessLogKind.Revoke,
                Outcome = PortalAccessOutcome.Ok,
                ReasonCode = PortalReasons.Revoked,
                At = now,
            });
            jobs.Schedule<PortalAccessJob>(job => job.HolderLeftAsync(orgId, connection.Id, CancellationToken.None), AfterTheExit);
            logger.LogInformation("Portal connection {ConnectionId} of org {OrgId} is closed: the person whose identity it used has left", connection.Id, orgId);
        }

        return connections.Count;
    }
}
