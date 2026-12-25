using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Memory;

public sealed partial class AgentMemoryService
{
    private const string SearchConfig = "simple";

    // Enough to choose the twenty that matter; the ones about other topics are already last.
    private const int MaxCandidates = 200;

    private static readonly TimeSpan UseGranularity = TimeSpan.FromHours(1);

    public async Task<IReadOnlyList<AgentRecalledMemory>> RecallAsync(Guid orgId, AgentMemoryQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await IsOnAsync(orgId, ct))
            return [];

        var now = Now;
        var topics = AgentMemoryVocabulary.TopicsOf(query.About);
        var place = await PlaceOfAsync(orgId, query.Subject, ct);
        var rows = await ByTopic(Pertinent(orgId, query.FlowId, place, now), topics).Take(MaxCandidates).ToListAsync(ct);
        rows.RemoveAll(row => row.Scope == AgentMemoryScope.GuestRequests && !IsForThisStay(row, place.Stay));

        var ranked = rows
            .Select(row => new Candidate(row, AgentMemoryKey.Parse(row.Key), AgentMemoryRules.Precedence(row.Scope, row.Trust)))
            .OrderBy(candidate => candidate.Precedence).ThenByDescending(candidate => candidate.Row.UpdatedAt).ThenBy(candidate => candidate.Row.Id)
            .ToList();
        var kept = new List<Candidate>(ranked.Count);
        foreach (var candidate in ranked)
        {
            // The rule of the house beats the one of the organization on the same thing: giving both would leave the choice to the model.
            if (!kept.Exists(stronger => IsOverruled(candidate, stronger)))
                kept.Add(candidate);
        }

        var chosen = kept
            .OrderBy(candidate => candidate.Key.Topics.Count == 0 || topics.Count == 0 || candidate.Key.Topics.Intersect(topics, StringComparer.Ordinal).Any() ? 0 : 1)
            .ThenBy(candidate => candidate.Precedence)
            .ThenByDescending(candidate => candidate.Row.UpdatedAt)
            .Take(AgentMemoryRules.MaxPerStep)
            .ToList();
        if (chosen.Count == 0)
            return [];

        var open = await db.AgentMemories.AsNoTracking()
            .Where(m => m.OrgId == orgId && m.Status == AgentMemoryStatus.Proposed && m.Source == AgentMemorySource.Operator)
            .ToListAsync(ct);
        if (!query.DryRun)
        {
            var ids = chosen.Select(candidate => candidate.Row.Id).ToList();
            var before = now - UseGranularity;
            await db.AgentMemories
                .Where(m => m.OrgId == orgId && ids.Contains(m.Id) && (m.LastUsedAt == null || m.LastUsedAt < before))
                .ExecuteUpdateAsync(set => set.SetProperty(m => m.LastUsedAt, now), ct);
        }

        return [.. chosen.Select(candidate => new AgentRecalledMemory(
            candidate.Row.Id,
            candidate.Row.Scope,
            candidate.Row.SubjectType,
            candidate.Row.SubjectId,
            AgentMemoryValue.FromStored(candidate.Row.Value),
            candidate.Row.Trust,
            open.Exists(other => Clash(other, candidate.Row))))];
    }

    private IQueryable<AgentMemory> Pertinent(Guid orgId, Guid? flowId, Place place, DateTime now) =>
        db.AgentMemories.AsNoTracking()
            .Where(m => m.OrgId == orgId && m.Status == AgentMemoryStatus.Active && (m.ExpiresAt == null || m.ExpiresAt > now))
            .Where(m => m.SourceReference == null || m.SourceReference != AgentMemoryRules.CountsReference)
            .Where(m =>
                m.Scope == AgentMemoryScope.Organization
                || m.Scope == AgentMemoryScope.Solutions
                || m.Scope == AgentMemoryScope.Supplier
                || (m.Scope == AgentMemoryScope.Property && m.PropertyId == place.PropertyId)
                || (m.Scope == AgentMemoryScope.GuestRequests && (m.PropertyId == null || m.PropertyId == place.PropertyId))
                || (m.Scope == AgentMemoryScope.Flow && m.SubjectId == flowId)
                || (m.Scope == AgentMemoryScope.Person && (m.SubjectType == AgentMemorySubjectTypes.Member || m.SubjectId == place.GuestId)));

    private IQueryable<AgentMemory> ByTopic(IQueryable<AgentMemory> rows, IReadOnlyList<string> topics)
    {
        if (topics.Count == 0 || !db.Database.IsNpgsql())
            return rows.OrderByDescending(m => m.UpdatedAt).ThenBy(m => m.Id);

        // The topics come from a closed list of ASCII words: always a valid tsquery.
        var wanted = string.Join(" | ", topics);
        return rows
            .OrderByDescending(m => EF.Functions.ToTsVector(SearchConfig, m.Key).Matches(EF.Functions.ToTsQuery(SearchConfig, wanted)))
            .ThenByDescending(m => m.UpdatedAt).ThenBy(m => m.Id);
    }

    private static bool IsOverruled(Candidate weaker, Candidate stronger)
    {
        if (!IsAboutPlace(weaker.Row.Scope) || !IsAboutPlace(stronger.Row.Scope))
            return Clash(weaker.Row, stronger.Row);
        return stronger.Key.Contradicts(weaker.Key);
    }

    private static bool IsAboutPlace(AgentMemoryScope scope) => scope is AgentMemoryScope.Organization or AgentMemoryScope.Property or AgentMemoryScope.Flow;

    private static bool IsForThisStay(AgentMemory row, GuestStayContext? stay) =>
        AgentMemoryValue.FromStored(row.Value).Facts?.GetValueOrDefault("context") is { } context && (stay?.Matches(context) ?? context == GuestStayContext.Anyone);

    private async Task<Place> PlaceOfAsync(Guid orgId, AgentSubject subject, CancellationToken ct)
    {
        var bookingId = subject.BookingId ?? (subject.Type == AgentSubjectTypes.Booking ? subject.Id : (Guid?)null);
        var propertyId = subject.PropertyId ?? (subject.Type == AgentSubjectTypes.Property ? subject.Id : (Guid?)null);
        if (bookingId is null)
            return new Place(propertyId, null, null);

        var booking = await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId && b.Id == bookingId)
            .Select(b => new
            {
                b.PropertyId,
                b.GuestId,
                b.ExpectedArrivalTime,
                b.NumberOfAdults,
                b.NumberOfChildren,
                b.CheckInDate,
                Language = db.GuestCheckInSessions.Where(s => s.BookingId == b.Id && s.Language != null).OrderByDescending(s => s.ExpiresAt).Select(s => s.Language).FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct);
        return booking is null
            ? new Place(propertyId, null, null)
            : new Place(
                booking.PropertyId, booking.GuestId,
                GuestStayContext.Of(booking.ExpectedArrivalTime, booking.NumberOfAdults, booking.NumberOfChildren, booking.Language, booking.CheckInDate));
    }

    private sealed record Place(Guid? PropertyId, Guid? GuestId, GuestStayContext? Stay);

    private sealed record Candidate(AgentMemory Row, AgentMemoryKey Key, int Precedence);
}
