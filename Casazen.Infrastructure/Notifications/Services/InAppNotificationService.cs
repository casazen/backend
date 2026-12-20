using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Notifications.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="IInAppNotificationService" />
/// <remarks>
/// <para><b>Whose rows.</b> <see cref="OwnNotifications"/> is the one place that says it: the rows of <c>UserId</c> whose org is
/// the org of the user (<c>User.OrgId</c>, the host org) or its supplier org (<c>User.SupplierOrgId</c>), read from the user's
/// row in the same statement. That is why the tenant filter is bypassed here: it knows the host org only (a supplier-only
/// account has none, and every row of it would be hidden), and a user who has left an org must not keep reading what happened
/// there. Every read, count and update goes through it, so no operation can reach a row of another user or another org.</para>
/// <para><b>Updates are single statements</b> (<c>ExecuteUpdate</c>), conditioned on <c>ReadAt IS NULL</c>: no tracked row to lose
/// a race on, nothing to fail if the retention deletes the row meanwhile, and a second call changes nothing.</para>
/// </remarks>
public sealed class InAppNotificationService(
    AppDbContext db,
    TimeProvider timeProvider,
    ILogger<InAppNotificationService> logger) : IInAppNotificationService
{
    public Task<InAppNotificationPage> ListAsync(
        string userId,
        bool unreadOnly,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default) =>
        ListAsync(userId, new InAppNotificationFilter(UnreadOnly: unreadOnly), page, pageSize, cancellationToken);

    public async Task<InAppNotificationPage> ListAsync(
        string userId,
        InAppNotificationFilter filter,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentNullException.ThrowIfNull(filter);
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, InAppNotificationLimits.MaxPageSize);

        var query = OwnNotifications(userId).Where(n => n.ArchivedAt == null);
        if (filter.UnreadOnly)
            query = query.Where(n => n.ReadAt == null);
        if (filter.ReadOnly)
            query = query.Where(n => n.ReadAt != null);
        if (filter.ToDoOnly)
        {
            var types = InAppNotificationToDo.Types.ToArray();
            query = query.Where(n => types.Contains(n.Type));
        }

        if (filter.Days is { } days)
        {
            var since = Now().AddDays(-Math.Clamp(days, 1, InAppNotificationToDo.MaxDays));
            query = query.Where(n => n.CreatedAt >= since);
        }

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(n => n.CreatedAt)
            .ThenByDescending(n => n.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(n => new InAppNotificationItem(n.Id, n.Type, n.EntityId, n.CreatedAt, n.ReadAt))
            .ToListAsync(cancellationToken);

        return new InAppNotificationPage(items, total, page, pageSize);
    }

    public async Task<int> CountUnreadAsync(string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        return await OwnNotifications(userId).CountAsync(n => n.ArchivedAt == null && n.ReadAt == null, cancellationToken);
    }

    public async Task MarkReadAsync(string userId, Guid notificationId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var now = Now();
        var updated = await OwnNotifications(userId)
            .Where(n => n.Id == notificationId && n.ReadAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(n => n.ReadAt, now), cancellationToken);
        if (updated > 0)
            return;

        // Nothing changed: it was read already (fine, idempotent), or it is not the user's (404, the same answer as for an id
        // that never existed, so an id of somebody else tells nothing).
        if (!await OwnNotifications(userId).AnyAsync(n => n.Id == notificationId, cancellationToken))
            throw new NotFoundException($"In-app notification {notificationId} not found for the caller");
    }

    public async Task<int> MarkAllReadAsync(string userId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        var now = Now();
        return await OwnNotifications(userId)
            .Where(n => n.ReadAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(n => n.ReadAt, now), cancellationToken);
    }

    public async Task<int> MarkEntityReadAsync(string userId, string type, Guid entityId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);

        var now = Now();
        return await OwnNotifications(userId)
            .Where(n => n.Type == type && n.EntityId == entityId && n.ReadAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(n => n.ReadAt, now), cancellationToken);
    }

    public async Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default)
    {
        var cutoff = Now().AddDays(-InAppNotificationLimits.RetentionDays);

        var deleted = await db.InAppNotifications
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(n => n.CreatedAt < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
        if (deleted > 0)
        {
            logger.LogInformation(
                "Deleted {Deleted} in-app notifications older than {Cutoff:O} ({RetentionDays} days)",
                deleted,
                cutoff,
                InAppNotificationLimits.RetentionDays);
        }

        return deleted;
    }

    internal IQueryable<InAppNotification> OwnNotifications(string userId) =>
        db.InAppNotifications
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(n => n.UserId == userId
                        && db.Users.Any(u => u.Id == userId && (u.OrgId == n.OrgId || u.SupplierOrgId == n.OrgId)));

    private DateTime Now() => UtcDateTime.TruncateToMicroseconds(timeProvider.GetUtcNow().UtcDateTime);
}
