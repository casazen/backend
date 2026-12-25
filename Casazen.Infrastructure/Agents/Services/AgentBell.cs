using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// The counter of the bell of who answers for a flow. The person chooses in the preferences, on the row of what the AI leaves to decide; a notice carries no text, only which run or
/// flow to open.
/// </summary>
public sealed class AgentBell(AppDbContext db, INotificationPreferenceService preferences, TimeProvider clock)
{
    private const NotificationEventType Kind = NotificationEventType.AiDraftToApprove;

    public Task RingAsync(AgentRun run, string type, string key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        return RingAsync(run.OrgId, run.PropertyId, run.OwnerUserId, type, run.Id, key, ct);
    }

    /// <summary>For what belongs to a whole flow and not to one of its cases.</summary>
    public Task RingAsync(AgentFlow flow, string type, string key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(flow);
        return RingAsync(flow.OrgId, null, flow.OwnerUserId, type, flow.Id, key, ct);
    }

    private async Task RingAsync(Guid orgId, Guid? propertyId, string userId, string type, Guid entityId, string key, CancellationToken ct)
    {
        if (await db.InAppNotifications.AsNoTracking().AnyAsync(n => n.DeliveryKey == key && n.UserId == userId, ct) || !await WantsAsync(orgId, propertyId, userId, ct))
            return;

        var row = Notice(orgId, userId, type, entityId, key);
        db.InAppNotifications.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { ConstraintName: InAppNotification.OncePerEventAndUserIndexName })
        {
            db.Entry(row).State = EntityState.Detached;
        }
    }

    /// <summary>Written with the change it tells about: the caller saves.</summary>
    public async Task AddOwnerChangedAsync(AgentFlow flow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(flow);
        if (await WantsAsync(flow.OrgId, null, flow.OwnerUserId, ct))
            db.InAppNotifications.Add(Notice(flow.OrgId, flow.OwnerUserId, AgentNotificationTypes.OwnerChanged, flow.Id, $"agent-flow:{flow.Id:N}:owner:{Now:yyyyMMddHHmmssfff}"));
    }

    /// <summary>Written with the request of the colleague it tells about: the caller saves.</summary>
    public async Task AddChangeRequestedAsync(AgentRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await WantsAsync(request.OrgId, null, request.UserId, ct))
            db.InAppNotifications.Add(Notice(request.OrgId, request.UserId, AgentNotificationTypes.ChangeRequested, request.Id, $"agent-request:{request.Id:N}"));
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private InAppNotification Notice(Guid orgId, string userId, string type, Guid entityId, string key) =>
        new() { OrgId = orgId, UserId = userId, Type = type, EntityId = entityId, DeliveryKey = key, CreatedAt = Now };

    // With no house the service would tell the administrators only, while the person to tell is the one the flow belongs to.
    private async Task<bool> WantsAsync(Guid orgId, Guid? propertyId, string userId, CancellationToken ct) =>
        propertyId is null
            ? (await preferences.GetAsync(userId, ct)).Events.Any(e => e.EventType == Kind && e.Channels.HasFlag(NotificationChannels.CounterOnly))
            : (await preferences.ResolveAsync(new NotificationEventContext(orgId, Kind, propertyId, OnlyUserId: userId), ct)).Any(r => r.NowChannels.HasFlag(NotificationChannels.CounterOnly));
}
