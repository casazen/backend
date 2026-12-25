using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Memory;

/// <summary>
/// Counts what the guests ask, by house, month of arrival, kind of stay and language, and turns the counts into indications («6 ospiti su 10…»). The messages are read once and
/// only the topic is kept. A month can be counted again: the numbers are replaced, never added.
/// </summary>
public sealed class GuestRequestCounter(AppDbContext db, IOptions<AgentMemoryOptions> options, TimeProvider clock)
{
    public const string TopicFact = "topic";
    public const string ContextFact = "context";
    public const string OutOfTenFact = "outOfTen";
    public const string RequestsFact = "requests";
    public const string MonthsFact = "months";

    private const int Months = 12;
    private const int Batch = 500;

    // A message that arrives late still belongs to the month of its stay: the last months are counted again every time.
    private const int MonthsCountedAgain = 2;

    public async Task CountAsync(Guid orgId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var thisMonth = FirstOfMonth(clock.TodayInRome());
        var firstMonth = thisMonth.AddMonths(1 - Months);

        var rows = await db.AgentMemories
            .Where(m => m.OrgId == orgId && m.Scope == AgentMemoryScope.GuestRequests)
            .ToListAsync(ct);
        var counts = rows.Where(row => row.SourceReference == AgentMemoryRules.CountsReference).ToList();
        foreach (var old in counts.Where(row => MonthOf(row.Key) < firstMonth).ToList())
        {
            db.AgentMemories.Remove(old);
            counts.Remove(old);
        }

        var known = counts.Select(row => MonthOf(row.Key)).ToHashSet();
        for (var month = firstMonth; month <= thisMonth; month = month.AddMonths(1))
        {
            if (month <= thisMonth.AddMonths(-MonthsCountedAgain) && known.Contains(month))
                continue;

            var houses = await CountMonthAsync(orgId, month, ct);
            foreach (var row in counts.Where(row => MonthOf(row.Key) == month && !houses.ContainsKey(row.PropertyId!.Value)).ToList())
            {
                db.AgentMemories.Remove(row);
                counts.Remove(row);
            }

            foreach (var (house, cells) in houses)
            {
                var row = counts.Find(row => row.PropertyId == house && MonthOf(row.Key) == month);
                if (row is null)
                {
                    row = System(orgId, house, KeyOf(month), now);
                    row.SourceReference = AgentMemoryRules.CountsReference;
                    row.ExpiresAt = RomeCalendar.StartOfDayUtc(month.AddMonths(Months + 1));
                    counts.Add(row);
                    db.AgentMemories.Add(row);
                }

                row.Value = new GuestRequestCounts(cells).ToJson();
                row.Occurrences = cells.Sum(cell => cell.Stays);
                row.UpdatedAt = now;
            }
        }

        Indicate(orgId, counts, [.. rows.Except(counts).Where(row => row.SourceReference != AgentMemoryRules.CountsReference)], now);
        await db.SaveChangesAsync(ct);
    }

    private async Task<Dictionary<Guid, List<GuestRequestCell>>> CountMonthAsync(Guid orgId, DateTime month, CancellationToken ct)
    {
        var until = month.AddMonths(1);
        var stays = await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId && b.CheckInDate >= month && b.CheckInDate < until && b.Status != BookingStatus.Cancelled)
            .Select(b => new
            {
                b.Id,
                b.PropertyId,
                b.ExpectedArrivalTime,
                b.NumberOfAdults,
                b.NumberOfChildren,
                b.CheckInDate,
                Language = db.GuestCheckInSessions.Where(s => s.BookingId == b.Id && s.Language != null).OrderByDescending(s => s.ExpiresAt).Select(s => s.Language).FirstOrDefault(),
            })
            .ToListAsync(ct);

        var asked = new Dictionary<Guid, HashSet<string>>();
        foreach (var ids in stays.Select(stay => stay.Id).Chunk(Batch))
        {
            var direct = await db.GuestMessages.AsNoTracking()
                .Where(m => m.OrgId == orgId && m.Sender == GuestMessageSender.Guest)
                .Join(db.GuestThreads.Where(t => ids.Contains(t.BookingId)), m => m.ThreadId, t => t.Id, (m, t) => new { t.BookingId, m.Text })
                .ToListAsync(ct);
            var portals = await db.OtaMessages.AsNoTracking()
                .Where(m => m.OrgId == orgId && m.Direction == OtaMessageDirection.Inbound)
                .Join(db.OtaMessageThreads.Where(t => t.BookingId != null && ids.Contains(t.BookingId.Value) && t.AnonymizedAt == null), m => m.ThreadId, t => t.Id, (m, t) => new { BookingId = t.BookingId!.Value, m.Text })
                .ToListAsync(ct);
            foreach (var message in direct.Concat(portals))
            {
                if (GuestRequestTopics.Of(message.Text) is { Count: > 0 } topics)
                    (asked.TryGetValue(message.BookingId, out var known) ? known : asked[message.BookingId] = new HashSet<string>(StringComparer.Ordinal)).UnionWith(topics);
            }
        }

        return stays
            .GroupBy(stay => stay.PropertyId)
            .ToDictionary(
                house => house.Key,
                house => house
                    .GroupBy(stay => GuestStayContext.Of(stay.ExpectedArrivalTime, stay.NumberOfAdults, stay.NumberOfChildren, stay.Language, stay.CheckInDate))
                    .Select(group => new GuestRequestCell(
                        group.Key.Arrival,
                        group.Key.Group,
                        group.Key.Language,
                        group.Key.Season,
                        group.Count(),
                        group.SelectMany(stay => asked.GetValueOrDefault(stay.Id) ?? []).CountBy(topic => topic).ToDictionary(pair => pair.Key, pair => pair.Value)))
                    .ToList());
    }

    // What most guests ask, for the whole organization and for a house that is different from the others. A person who removed an indication does not get it back.
    private void Indicate(Guid orgId, List<AgentMemory> counts, List<AgentMemory> shown, DateTime now)
    {
        var houses = counts
            .GroupBy(row => row.PropertyId!.Value)
            .ToDictionary(group => group.Key, group => group.SelectMany(row => GuestRequestCounts.FromStored(row.Value).Cells).ToList());
        var everywhere = houses.Values.SelectMany(cells => cells).ToList();
        var stillTrue = new HashSet<Guid>();
        foreach (var topic in GuestRequestTopics.All)
        {
            var common = Best(topic, everywhere);
            if (common is not null)
                Show(null, topic, common);
            if (houses.Count < 2)
                continue;

            foreach (var (house, cells) in houses)
            {
                if (Best(topic, cells) is { } own && (common is null || Math.Abs(own.Share - common.Share) >= options.Value.HouseDifference))
                    Show(house, topic, own);
            }
        }

        db.AgentMemories.RemoveRange(shown.Where(row => row.Status == AgentMemoryStatus.Active && !stillTrue.Contains(row.Id)));

        void Show(Guid? house, string topic, Indication indication)
        {
            var key = AgentMemoryKey.Noticed([topic]).ToString();
            var row = shown.Find(row => row.PropertyId == house && row.Key == key);
            if (row is { Status: AgentMemoryStatus.Rejected })
                return;
            if (row is null)
                db.AgentMemories.Add(row = System(orgId, house, key, now));

            stillTrue.Add(row.Id);
            row.Value = AgentMemoryValue.Noticed(AgentMemoryCodes.GuestRequest, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TopicFact] = topic,
                [ContextFact] = indication.Context,
                [OutOfTenFact] = Math.Round(indication.Share * 10, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture),
                [RequestsFact] = indication.Requests.ToString(CultureInfo.InvariantCulture),
                [MonthsFact] = Months.ToString(CultureInfo.InvariantCulture),
            }).ToJson();
            row.Occurrences = indication.Requests;
            row.UpdatedAt = now;
        }
    }

    // The context where the request is clearly more frequent than elsewhere, or all the stays when it makes no difference.
    private Indication? Best(string topic, IReadOnlyList<GuestRequestCell> cells)
    {
        var all = In(GuestStayContext.Anyone);
        var narrower = cells.SelectMany(cell => cell.Context.Codes).Distinct(StringComparer.Ordinal).Where(code => code != GuestStayContext.Anyone)
            .Select(In)
            .OfType<Indication>()
            .Where(indication => indication.Share >= options.Value.GuestShare && indication.Share >= options.Value.ContextLift * ShareOfAll())
            .OrderByDescending(indication => indication.Share).ThenBy(indication => indication.Context, StringComparer.Ordinal)
            .FirstOrDefault();
        return narrower ?? (all is not null && all.Share >= options.Value.GuestShare ? all : null);

        decimal ShareOfAll() => (decimal)cells.Sum(cell => cell.Asked.GetValueOrDefault(topic)) / Math.Max(1, cells.Sum(cell => cell.Stays));

        Indication? In(string context)
        {
            var inside = cells.Where(cell => cell.Context.Matches(context)).ToList();
            var requests = inside.Sum(cell => cell.Asked.GetValueOrDefault(topic));
            return requests < options.Value.GuestCases ? null : new Indication(context, (decimal)requests / inside.Sum(cell => cell.Stays), requests);
        }
    }

    private static AgentMemory System(Guid orgId, Guid? house, string key, DateTime now) => new()
    {
        OrgId = orgId,
        Scope = AgentMemoryScope.GuestRequests,
        SubjectType = house is null ? null : AgentMemorySubjectTypes.Property,
        SubjectId = house,
        PropertyId = house,
        Key = key,
        Source = AgentMemorySource.System,
        Trust = AgentMemoryTrust.Inferred,
        Status = AgentMemoryStatus.Active,
        CreatedAt = now,
        UpdatedAt = now,
    };

    private static DateTime FirstOfMonth(DateTime day) => new(day.Year, day.Month, 1, 0, 0, 0, day.Kind);

    private static string KeyOf(DateTime month) => $"counts|{month.ToString("yyyyMM", CultureInfo.InvariantCulture)}|";

    private static DateTime MonthOf(string key) =>
        DateTime.SpecifyKind(DateTime.ParseExact(key.Split('|')[1], "yyyyMM", CultureInfo.InvariantCulture), DateTimeKind.Utc);

    private sealed record Indication(string Context, decimal Share, int Requests);
}
