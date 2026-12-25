using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Search;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Search;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentNameDirectory(AppDbContext db) : IAgentNameDirectory
{
    private const int WordsPerQuery = 500;

    private const int MaxPeoplePerQuery = 500;

    // Words of the addresses in the guests' search key: «booking.com» in a text would otherwise select everyone with such an address.
    private static readonly HashSet<string> AddressWords = new(StringComparer.Ordinal)
    {
        "com", "net", "org", "www", "http", "https", "gmail", "hotmail", "outlook", "yahoo", "icloud", "libero", "example", "mail", "email", "info",
    };

    public async Task<IReadOnlyList<AgentPromptPerson>> FindAsync(Guid orgId, IReadOnlyCollection<string> terms, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(terms);
        if (terms.Count == 0)
            return [];

        var people = new List<AgentPromptPerson>();
        foreach (var chunk in terms.Distinct(StringComparer.Ordinal).Chunk(WordsPerQuery))
        {
            people.AddRange(await FindGuestsAsync(orgId, chunk, ct));
            people.AddRange(await FindOthersAsync(orgId, chunk, ct));
        }

        people.AddRange(await FindSuppliersAsync(orgId, ct));
        return people;
    }

    private async Task<IEnumerable<AgentPromptPerson>> FindGuestsAsync(Guid orgId, IReadOnlyCollection<string> terms, CancellationToken ct)
    {
        var guests = db.Guests.IgnoreQueryFilters().AsNoTracking().Where(guest => guest.OrgId == orgId);
        if (db.Database.IsNpgsql())
        {
            var words = terms
                .SelectMany(term => SearchText.Fold(term).Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Where(word => word.Length > 1 && !AddressWords.Contains(word))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (words.Count == 0)
                return [];

            // Folded words hold only a-z and 0-9, so the text of the query is always a valid tsquery.
            var query = string.Join(" | ", words);
            guests = guests
                .Where(guest => EF.Functions
                    .ToTsVector(SearchKeyModel.TextSearchConfig, EF.Property<string>(guest, SearchKeyModel.KeyProperty) ?? string.Empty)
                    .Matches(EF.Functions.ToTsQuery(SearchKeyModel.TextSearchConfig, query)))
                .OrderByDescending(guest => EF.Functions
                    .ToTsVector(SearchKeyModel.TextSearchConfig, EF.Property<string>(guest, SearchKeyModel.KeyProperty) ?? string.Empty)
                    .Rank(EF.Functions.ToTsQuery(SearchKeyModel.TextSearchConfig, query)))
                .ThenBy(guest => guest.Id)
                .Take(MaxPeoplePerQuery);
        }

        var rows = await guests.Select(guest => new { guest.FirstName, guest.LastName }).ToListAsync(ct);
        return rows.Select(row => new AgentPromptPerson(AgentPersonKind.Guest, $"{row.FirstName} {row.LastName}"));
    }

    private async Task<IEnumerable<AgentPromptPerson>> FindOthersAsync(Guid orgId, IReadOnlyCollection<string> terms, CancellationToken ct)
    {
        var written = terms.Concat(terms.Select(SearchText.Fold)).Where(term => term.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var companions = await db.StayGuests.IgnoreQueryFilters().AsNoTracking()
            .Where(guest => guest.OrgId == orgId && (written.Contains(guest.LastName.ToLower()) || written.Contains(guest.FirstName.ToLower())))
            .Select(guest => new { guest.FirstName, guest.LastName })
            .Distinct()
            .OrderByDescending(guest => written.Contains(guest.LastName.ToLower()) && written.Contains(guest.FirstName.ToLower()))
            .ThenBy(guest => guest.LastName).ThenBy(guest => guest.FirstName)
            .Take(MaxPeoplePerQuery)
            .ToListAsync(ct);
        var owners = await db.PropertyOwners.IgnoreQueryFilters().AsNoTracking()
            .Where(owner => owner.OrgId == orgId && (written.Contains(owner.LastName.ToLower()) || written.Contains(owner.FirstName.ToLower())))
            .Select(owner => new { owner.FirstName, owner.LastName })
            .Distinct()
            .OrderBy(owner => owner.LastName).ThenBy(owner => owner.FirstName)
            .Take(MaxPeoplePerQuery)
            .ToListAsync(ct);

        return companions.Select(row => new AgentPromptPerson(AgentPersonKind.Guest, $"{row.FirstName} {row.LastName}"))
            .Concat(owners.Select(row => new AgentPromptPerson(AgentPersonKind.Owner, $"{row.FirstName} {row.LastName}")));
    }

    private async Task<IEnumerable<AgentPromptPerson>> FindSuppliersAsync(Guid orgId, CancellationToken ct)
    {
        var known = db.TrustedSuppliers.IgnoreQueryFilters().Where(supplier => supplier.OrgId == orgId).Select(supplier => supplier.SupplierOrgId)
            .Union(db.ServiceRequests.IgnoreQueryFilters().Where(request => request.OrgId == orgId).Select(request => request.SupplierOrgId));
        var legal = await db.SupplierProfiles.AsNoTracking().Where(profile => known.Contains(profile.OrgId)).Select(profile => profile.LegalName).ToListAsync(ct);
        var shown = await db.Orgs.IgnoreQueryFilters().AsNoTracking().Where(org => known.Contains(org.Id)).Select(org => org.DisplayName).ToListAsync(ct);
        return legal.Concat(shown).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => new AgentPromptPerson(AgentPersonKind.Supplier, name));
    }
}
