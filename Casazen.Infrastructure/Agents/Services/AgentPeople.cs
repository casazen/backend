using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

internal static class AgentPeople
{
    public static async Task<IReadOnlyDictionary<string, string>> NamesAsync(AppDbContext db, IEnumerable<string> userIds, CancellationToken ct)
    {
        var ids = userIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
            return new Dictionary<string, string>();

        var people = await db.Users.AsNoTracking().Where(user => ids.Contains(user.Id)).Select(user => new { user.Id, user.FirstName, user.LastName }).ToListAsync(ct);
        return people.ToDictionary(person => person.Id, person => $"{person.FirstName} {person.LastName}".Trim(), StringComparer.Ordinal);
    }
}
