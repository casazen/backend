using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Platform.Services;

/// <summary>Readable names of the staff who did something («Sara T.»), from the account ids kept in the audit columns. Never the email.</summary>
internal static class StaffNames
{
    public static async Task<IReadOnlyDictionary<string, string>> StaffNamesAsync(
        this AppDbContext db, IEnumerable<string?> userIds, CancellationToken cancellationToken)
    {
        var ids = userIds.OfType<string>().Where(id => id.Length > 0).Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<string, string>();

        var people = await db.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.FirstName, u.LastName })
            .ToListAsync(cancellationToken);
        return people
            .Where(p => !string.IsNullOrWhiteSpace(p.FirstName))
            .ToDictionary(p => p.Id, p => Short(p.FirstName, p.LastName));
    }

    public static async Task<string?> StaffNameAsync(this AppDbContext db, string? userId, CancellationToken cancellationToken) =>
        (await db.StaffNamesAsync([userId], cancellationToken)).Values.FirstOrDefault();

    public static string? NameOf(this IReadOnlyDictionary<string, string> names, string? userId) =>
        userId is null ? null : names.GetValueOrDefault(userId);

    private static string Short(string first, string? last)
    {
        var surname = last?.Trim();
        return string.IsNullOrEmpty(surname) ? first.Trim() : $"{first.Trim()} {char.ToUpperInvariant(surname[0])}.";
    }
}
