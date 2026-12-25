using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Infrastructure.Agents.Jobs;
using Hangfire;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>What comes after a change of a connection: its check, and the flows that were waiting for it.</summary>
public sealed class PortalFollowUp(PortalStore store, PortalWaits waits, IBackgroundJobClient jobs)
{
    internal Task<PortalConnection?> CheckAsync(PortalConnection connection, CancellationToken ct) => CheckAsync(connection.OrgId, connection.Id, ct);

    internal async Task<PortalConnection?> CheckAsync(Guid orgId, Guid id, CancellationToken ct)
    {
        var row = await store.ChangeAsync(
            orgId, id,
            row =>
            {
                row.Status = PortalConnectionStatus.Testing;
                row.LastErrorCode = null;
            },
            ct);
        jobs.Enqueue<PortalAccessJob>(job => job.CheckAsync(orgId, id, CancellationToken.None));
        return row;
    }

    /// <summary>Somebody is in: the flows go on, or the check that stopped at the door does.</summary>
    internal async Task EnteredAsync(Guid orgId, Guid id, CancellationToken ct)
    {
        if (await store.FindAsync(orgId, id, ct) is not { } connection || connection.Status == PortalConnectionStatus.Revoked)
            return;

        if (connection.Status == PortalConnectionStatus.Connected)
            await waits.WakeAsync(orgId, id, ct);
        else
            await CheckAsync(orgId, id, ct);
    }

    /// <summary>The connection closed by itself. The flows stop waiting for it and look at why, so the person is asked for what is missing now.</summary>
    internal Task ClosedAsync(Guid orgId, Guid id, CancellationToken ct) => waits.WakeAsync(orgId, id, ct);

    internal async Task HolderLeftAsync(Guid orgId, Guid id, CancellationToken ct)
    {
        await ClosedAsync(orgId, id, ct);
        if (await store.OwnerOfAsync(orgId, ct) is { } owner)
            await store.RingAsync(orgId, owner, PortalNotificationTypes.Stopped, id, $"portal-holder-left:{id:N}:{store.Now:yyyyMMdd}", ct);
    }

    internal void AskNewCode(Guid orgId, Guid id) => jobs.Enqueue<PortalAccessJob>(job => job.SignInAsync(orgId, id, CancellationToken.None));

    internal void TypeCode(Guid orgId, Guid id) => jobs.Enqueue<PortalAccessJob>(job => job.TypeCodeAsync(orgId, id, CancellationToken.None));
}
