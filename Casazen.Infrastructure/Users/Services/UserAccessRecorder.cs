using Casazen.Core.Features;
using Casazen.Core.Users.Contracts;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Users.Services;

public sealed class UserAccessRecorder(AppDbContext db, IFeatureFlags flags, TimeProvider clock) : IUserAccessRecorder
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    public async Task RecordAsync(string userId, CancellationToken cancellationToken = default)
    {
        // The last access is personal data: nothing is recorded until the team list may show it.
        if (!flags.IsEnabled(FeatureFlags.MemberLastAccess) || string.IsNullOrWhiteSpace(userId))
            return;

        var now = clock.GetUtcNow().UtcDateTime;
        var user = await db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user is null || user.LastAccessAt > now - Interval)
            return;

        user.LastAccessAt = now;
        await db.SaveChangesAsync(cancellationToken);
    }
}
