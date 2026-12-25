using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

internal static class AgentPeople
{
    /// <summary>The names the team can read. Who is in CasaZen without one is there with <c>null</c>, who is not there any more is missing.</summary>
    public static async Task<IReadOnlyDictionary<string, string?>> NamesAsync(AppDbContext db, IEnumerable<string> userIds, CancellationToken ct)
    {
        var ids = userIds.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
            return new Dictionary<string, string?>();

        var people = await db.Users.AsNoTracking().Where(user => ids.Contains(user.Id)).Select(user => new { user.Id, user.FirstName, user.LastName }).ToListAsync(ct);
        return people.ToDictionary(person => person.Id, person => NameToShow($"{person.FirstName} {person.LastName}"), StringComparer.Ordinal);
    }

    /// <summary>Who signs up without a name gets the address as the name: the team must not read it.</summary>
    public static string? NameToShow(string? name) => name?.Trim() is { Length: > 0 } said && !said.Contains('@', StringComparison.Ordinal) ? said : null;
}
