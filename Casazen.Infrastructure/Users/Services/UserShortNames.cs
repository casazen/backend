using Casazen.Core.Users.Contracts;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Users.Services;

internal static class UserShortNames
{
    public static async Task<Dictionary<string, string>> OfAsync(AppDbContext db, IEnumerable<string?> userIds, CancellationToken ct)
    {
        var ids = userIds.OfType<string>().Distinct().ToList();
        if (ids.Count == 0)
            return [];
        return (await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.FirstName, u.LastName }).ToListAsync(ct))
            .ToDictionary(u => u.Id, u => string.IsNullOrWhiteSpace(u.LastName) ? u.FirstName.Trim() : $"{u.FirstName.Trim()} {u.LastName.Trim()[0]}.");
    }

    // Only the short name leaves the server: the author of a change is shown to the whole team, never with an email.
    public static async Task<UserReference?> ReferenceOfAsync(AppDbContext db, string? userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return null;
        var names = await OfAsync(db, [userId], ct);
        return names.TryGetValue(userId, out var name) ? new UserReference(userId, string.IsNullOrWhiteSpace(name) ? null : name) : null;
    }
}
