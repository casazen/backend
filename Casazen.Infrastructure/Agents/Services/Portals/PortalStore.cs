using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>
/// Reads and writes the connections. A person, a message with a code and the browser touch the same row at the same moment: every change starts from the row as it is now and is
/// saved at once, so none undoes another.
/// </summary>
public sealed class PortalStore(IServiceScopeFactory scopes, TimeProvider clock)
{
    private const int MaxAttempts = 6;

    private static readonly TimeSpan DefaultPatience = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan TurnPause = TimeSpan.FromMilliseconds(500);

    public DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>The day it is in Italy, where the filings are due.</summary>
    public DateOnly Today => clock.TodayInRomeAsDateOnly();

    public async Task<PortalConnection?> FindAsync(Guid orgId, Guid id, CancellationToken ct)
    {
        await using var scope = EnterOrg(orgId);
        return await Db(scope).PortalConnections.AsNoTracking().FirstOrDefaultAsync(row => row.OrgId == orgId && row.Id == id, ct);
    }

    /// <summary>The connection a message was sent to: its address names no organization.</summary>
    public async Task<PortalConnection?> FindAnywhereAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await Db(scope).PortalConnections.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking().FirstOrDefaultAsync(row => row.Id == id, ct);
    }

    public async Task<IReadOnlyList<PortalConnection>> ListAsync(Guid orgId, CancellationToken ct)
    {
        await using var scope = EnterOrg(orgId);
        return await Db(scope).PortalConnections.AsNoTracking().Where(row => row.OrgId == orgId).OrderBy(row => row.Label).ThenBy(row => row.CreatedAt).ToListAsync(ct);
    }

    public async Task AddAsync(PortalConnection connection, CancellationToken ct)
    {
        await using var scope = EnterOrg(connection.OrgId);
        Db(scope).PortalConnections.Add(connection);
        PortalConsentRegister.Write(Db(scope), connection, null, PortalConsentGiven.Of(connection), null, Now);
        await Db(scope).SaveChangesAsync(ct);
    }

    /// <summary>The row after the change, or null when it is not there any more. <paramref name="byUserId"/> is who asked for it, when it can end the consent of somebody.</summary>
    public Task<PortalConnection?> ChangeAsync(Guid orgId, Guid id, Action<PortalConnection> change, CancellationToken ct, string? byUserId = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        return SaveAsync(
            orgId, id,
            (_, row) =>
            {
                change(row);
                row.UpdatedAt = Now;
                return row;
            },
            byUserId, ct);
    }

    public Task RemoveAsync(Guid orgId, Guid id, string byUserId, CancellationToken ct) => SaveAsync(
        orgId, id,
        (db, row) =>
        {
            db.PortalConnections.Remove(row);
            return null;
        },
        byUserId, ct);

    private async Task<PortalConnection?> SaveAsync(Guid orgId, Guid id, Func<AppDbContext, PortalConnection, PortalConnection?> write, string? byUserId, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var scope = EnterOrg(orgId);
            var row = await Db(scope).PortalConnections.FirstOrDefaultAsync(row => row.OrgId == orgId && row.Id == id, ct);
            if (row is null)
                return null;

            var consent = PortalConsentGiven.Of(row);
            var written = write(Db(scope), row);
            PortalConsentRegister.Write(Db(scope), row, consent, PortalConsentGiven.Of(written), byUserId, Now);
            try
            {
                await Db(scope).SaveChangesAsync(ct);
                return written;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxAttempts)
            {
                // Somebody else wrote it in between.
            }
        }
    }

    /// <summary>One access at a time on a connection: two together would send two codes, or count as two refusals. Null when the other one takes too long.</summary>
    public async Task<IAsyncDisposable?> TakeTurnAsync(Guid orgId, Guid id, CancellationToken ct, TimeSpan? patience = null)
    {
        var scope = EnterOrg(orgId);
        var attempts = (int)((patience ?? DefaultPatience) / TurnPause);
        try
        {
            for (var attempt = 0; attempt <= attempts; attempt++)
            {
                if (attempt > 0)
                    await Task.Delay(TurnPause, ct);
                if (await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(Db(scope), PostgresAdvisoryLocks.Scope.AgentPortalAccess, id.ToString("N"), ct) is { } held)
                    return new Turn(held, scope);
            }
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }

        await scope.DisposeAsync();
        return null;
    }

    public async Task LogAsync(
        PortalConnection connection, PortalAccessLogKind kind, PortalAccessOutcome outcome, string? reasonCode, Guid? runId, string? userId, CancellationToken ct)
    {
        await using var scope = EnterOrg(connection.OrgId);
        Db(scope).PortalAccessLogs.Add(new PortalAccessLog
        {
            OrgId = connection.OrgId,
            ConnectionId = connection.Id,
            RunId = runId,
            UserId = userId,
            Kind = kind,
            Outcome = outcome,
            ReasonCode = reasonCode,
            At = Now,
        });
        await Db(scope).SaveChangesAsync(ct);
    }

    public async Task<string?> OwnerOfAsync(Guid orgId, CancellationToken ct)
    {
        await using var scope = EnterOrg(orgId);
        return await Db(scope).OrgMembers.AsNoTracking()
            .Where(member => member.OrgId == orgId && member.Role == OrgRole.Owner && member.Status == OrgMemberStatus.Active).Select(member => member.UserId).FirstOrDefaultAsync(ct);
    }

    public async Task RingAsync(Guid orgId, string userId, string type, Guid entityId, string key, CancellationToken ct)
    {
        await using var scope = EnterOrg(orgId);
        var db = Db(scope);
        if (await db.InAppNotifications.AsNoTracking().AnyAsync(row => row.DeliveryKey == key && row.UserId == userId, ct) || !await WantsAsync(scope, userId, type, ct))
            return;

        db.InAppNotifications.Add(new InAppNotification { OrgId = orgId, UserId = userId, Type = type, EntityId = entityId, DeliveryKey = key, CreatedAt = Now });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { ConstraintName: InAppNotification.OncePerEventAndUserIndexName })
        {
            // It rang in the meantime.
        }
    }

    // Somebody used the identity of the person: they are told whatever they chose. The rest follows the row of what the AI leaves to decide, as the other notices of the agents.
    private static async Task<bool> WantsAsync(AsyncServiceScope scope, string userId, string type, CancellationToken ct) =>
        type == PortalNotificationTypes.AutomaticAccess
        || (await scope.ServiceProvider.GetRequiredService<INotificationPreferenceService>().GetAsync(userId, ct)).Events
            .Any(chosen => chosen.EventType == NotificationEventType.AiDraftToApprove && chosen.Channels.HasFlag(NotificationChannels.CounterOnly));

    private AsyncServiceScope EnterOrg(Guid orgId)
    {
        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        return scope;
    }

    private static AppDbContext Db(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<AppDbContext>();

    private sealed class Turn(IAsyncDisposable held, AsyncServiceScope scope) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await held.DisposeAsync();
            await scope.DisposeAsync();
        }
    }
}
