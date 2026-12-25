using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Search;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Memory;

/// <summary>What a memory can be about, always read inside the organization: a house, a supplier the organization works with, a member of the team, a guest, a flow.</summary>
public sealed class AgentMemorySubjects(AppDbContext db)
{
    public async Task<AgentMemorySubjectView?> FindAsync(Guid orgId, string type, Guid id, CancellationToken ct)
    {
        var labels = await LabelsAsync(orgId, [(type, id)], ct);
        return labels.TryGetValue((type, id), out var label) ? new AgentMemorySubjectView(type, id, label) : null;
    }

    /// <summary>A subject that is no longer there has no entry.</summary>
    public async Task<IReadOnlyDictionary<(string Type, Guid Id), string>> LabelsAsync(Guid orgId, IReadOnlyCollection<(string Type, Guid Id)> subjects, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subjects);

        var labels = new Dictionary<(string, Guid), string>();
        foreach (var group in subjects.Distinct().GroupBy(subject => subject.Type))
        {
            var ids = group.Select(subject => subject.Id).ToList();
            foreach (var (id, label) in await NamesAsync(orgId, group.Key, ids, ct))
                labels[(group.Key, id)] = label;
        }

        return labels;
    }

    /// <summary>
    /// The subjects a sentence names. A house has to be named in full; for a supplier or a colleague the first name is enough, because that is how people speak of them. When one
    /// name is inside another («Casa Rosa» and «Casa Rosa 2») only the longer one counts.
    /// </summary>
    public async Task<IReadOnlyList<AgentMemorySubjectView>> NamedInAsync(Guid orgId, string text, AgentReach reach, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reach);
        var sentence = $" {SearchText.Fold(text)} ";

        var houses = (await NamesAsync(orgId, AgentMemorySubjectTypes.Property, null, ct))
            .Where(house => reach.Reaches(house.Id))
            .Select(house => (Subject: new AgentMemorySubjectView(AgentMemorySubjectTypes.Property, house.Id, house.Label), Name: Plain(house.Label)))
            .Where(house => house.Name.Length > 0 && sentence.Contains($" {house.Name} ", StringComparison.Ordinal))
            .ToList();
        houses = [.. houses.Where(house => !houses.Exists(other => other.Name.Length > house.Name.Length && $" {other.Name} ".Contains($" {house.Name} ", StringComparison.Ordinal)))];
        if (houses.Count > 0 || !AgentMemoryRules.ReachesOrganization(reach))
            return [.. houses.Select(house => house.Subject)];

        var people = new List<(AgentMemorySubjectView Subject, bool Full)>();
        foreach (var type in new[] { AgentMemorySubjectTypes.Supplier, AgentMemorySubjectTypes.Member })
        {
            foreach (var (id, label) in await NamesAsync(orgId, type, null, ct))
            {
                var name = Plain(label);
                var full = name.Length > 0 && sentence.Contains($" {name} ", StringComparison.Ordinal);
                if (full || (name.Split(' ')[0] is { Length: >= 3 } first && sentence.Contains($" {first} ", StringComparison.Ordinal)))
                    people.Add((new AgentMemorySubjectView(type, id, label), full));
            }
        }

        return [.. people.Where(person => person.Full || !people.Exists(other => other.Full)).Select(person => person.Subject)];
    }

    private async Task<List<(Guid Id, string Label)>> NamesAsync(Guid orgId, string type, List<Guid>? ids, CancellationToken ct)
    {
        var rows = type switch
        {
            AgentMemorySubjectTypes.Property => await db.Properties.AsNoTracking()
                .Where(p => p.OrgId == orgId && (ids == null || ids.Contains(p.Id)))
                .Select(p => new Named(p.Id, p.Name)).ToListAsync(ct),
            AgentMemorySubjectTypes.Supplier => await db.TrustedSuppliers.AsNoTracking()
                .Where(t => t.OrgId == orgId && t.RemovedAt == null && (ids == null || ids.Contains(t.SupplierOrgId)))
                .Join(db.SupplierProfiles, t => t.SupplierOrgId, p => p.OrgId, (_, p) => new Named(p.OrgId, p.LegalName))
                .ToListAsync(ct),
            AgentMemorySubjectTypes.Member => await db.OrgMembers.AsNoTracking()
                .Where(m => m.OrgId == orgId && m.Status == OrgMemberStatus.Active && (ids == null || ids.Contains(m.Id)))
                .Select(m => new Named(m.Id, m.User.FirstName + " " + m.User.LastName)).ToListAsync(ct),
            AgentMemorySubjectTypes.Flow => await db.AgentFlows.AsNoTracking()
                .Where(f => f.OrgId == orgId && f.DeletedAt == null && (ids == null || ids.Contains(f.Id)))
                .Select(f => new Named(f.Id, f.Name)).ToListAsync(ct),
            AgentMemorySubjectTypes.Guest when ids is not null => await db.Guests.AsNoTracking()
                .Where(g => g.OrgId == orgId && !g.IsDeleted && g.DataAnonymizedDate == null && ids.Contains(g.Id))
                .Select(g => new Named(g.Id, g.FirstName + " " + g.LastName)).ToListAsync(ct),
            _ => [],
        };
        // A colleague with no name but the address is not named: nobody calls them that, and the team must not read it.
        if (type == AgentMemorySubjectTypes.Member)
            rows = [.. rows.Where(row => AgentPeople.NameToShow(row.Name) is not null)];
        return [.. rows.DistinctBy(row => row.Id).Select(row => (row.Id, row.Name.Trim()))];
    }

    // «Marco Rossi (TEST)» is said «Marco Rossi».
    private static string Plain(string label)
    {
        var note = label.IndexOf('(', StringComparison.Ordinal);
        return SearchText.Fold(note > 0 ? label[..note] : label);
    }

    private sealed record Named(Guid Id, string Name);
}
