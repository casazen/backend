using Casazen.Core.Entities;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Notifications.Services;

/// <summary>A single recipient's delivery key. Only recurring alerts can renew an existing claim.</summary>
internal sealed class EmailDeliverySlot(AppDbContext db, Guid orgId, string userId, string key)
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private IQueryable<NotificationEmailSlot> RecipientSlots => db.NotificationEmailSlots
        .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
        .Where(s => s.OrgId == orgId && s.UserId == userId);

    private IQueryable<NotificationEmailSlot> Current => RecipientSlots.Where(s => s.ThreadKey == key);

    internal async Task<bool> ClaimAsync(DateTime atUtc, CancellationToken ct, TimeSpan? interval = null)
    {
        var at = Stamp(atUtc);
        var renewed = interval is { } delay && await RenewAsync(at, at - delay, ct);
        if (!renewed && !await InsertAsync(at, ct))
            return false;

        var cutoff = at - Retention;
        await DeleteAsync(RecipientSlots.Where(s => s.LastEmailAt < cutoff), ct);
        return true;
    }

    private async Task<bool> InsertAsync(DateTime at, CancellationToken ct)
    {
        if (await Current.AsNoTracking().AnyAsync(ct))
            return false;

        var created = new NotificationEmailSlot { OrgId = orgId, UserId = userId, ThreadKey = key, LastEmailAt = at };
        db.NotificationEmailSlots.Add(created);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (OrgTeamAccess.IsUniqueViolation(ex, NotificationEmailSlot.OncePerUserAndThreadIndexName))
        {
            db.Entry(created).State = EntityState.Detached;
            return false;
        }
        catch
        {
            db.Entry(created).State = EntityState.Detached;
            throw;
        }
    }

    private async Task<bool> RenewAsync(DateTime at, DateTime cutoff, CancellationToken ct)
    {
        var available = Current.Where(s => s.LastEmailAt <= cutoff);
        if (db.Database.IsRelational())
            return await available.ExecuteUpdateAsync(set => set.SetProperty(s => s.LastEmailAt, at), ct) == 1;

        var slot = await available.FirstOrDefaultAsync(ct);
        if (slot is null)
            return false;

        slot.LastEmailAt = at;
        await db.SaveChangesAsync(ct);
        return true;
    }

    internal Task ReleaseAsync(CancellationToken ct, DateTime? claimedAtUtc = null)
    {
        var claimed = Current;
        if (claimedAtUtc is { } value)
        {
            // A failed send must not release a newer claim on the same thread.
            var at = Stamp(value);
            claimed = claimed.Where(s => s.LastEmailAt == at);
        }
        return DeleteAsync(claimed, ct);
    }

    private async Task DeleteAsync(IQueryable<NotificationEmailSlot> slots, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            await slots.ExecuteDeleteAsync(ct);
            return;
        }

        db.NotificationEmailSlots.RemoveRange(await slots.ToListAsync(ct));
        await db.SaveChangesAsync(ct);
    }

    private static DateTime Stamp(DateTime value) => UtcDateTime.TruncateToMicroseconds(UtcDateTime.Normalize(value));
}
