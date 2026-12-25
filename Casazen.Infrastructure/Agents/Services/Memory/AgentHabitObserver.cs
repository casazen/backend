using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Entities.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Bookings.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Memory;

/// <summary>Reads the habits in the data CasaZen already has, with queries and no AI: a supplier who never takes the same day, a check-out time agreed again and again.</summary>
public sealed class AgentHabitObserver(AppDbContext db, IAgentMemory memory, IOptions<AgentMemoryOptions> options, TimeProvider clock)
{
    public const string DayFact = "day";
    public const string CasesFact = "cases";
    public const string TotalFact = "total";
    public const string TimeFact = "time";

    public async Task ObserveAsync(Guid orgId, CancellationToken ct)
    {
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-options.Value.HabitWindowDays);
        await DaysOffAsync(orgId, since, ct);
        await CheckOutTimesAsync(orgId, since, ct);
    }

    private async Task DaysOffAsync(Guid orgId, DateTime since, CancellationToken ct)
    {
        // Only who refused often enough is read: the others have no habit to show.
        var suppliers = await db.ServiceRequests.AsNoTracking()
            .Where(r => r.OrgId == orgId && r.Status == ServiceRequestStatus.Rifiutato && r.ScheduledStartUtc >= since)
            .GroupBy(r => r.SupplierOrgId)
            .Where(group => group.Count() >= AgentMemoryRules.CasesToPropose)
            .Select(group => group.Key)
            .ToListAsync(ct);
        if (suppliers.Count == 0)
            return;

        var answered = await db.ServiceRequests.AsNoTracking()
            .Where(r => r.OrgId == orgId && suppliers.Contains(r.SupplierOrgId) && r.ScheduledStartUtc >= since && r.Status != ServiceRequestStatus.Richiesto && r.Status != ServiceRequestStatus.Annullato)
            .Select(r => new { r.SupplierOrgId, Start = r.ScheduledStartUtc!.Value, Refused = r.Status == ServiceRequestStatus.Rifiutato })
            .ToListAsync(ct);
        foreach (var group in answered.Select(r => new { r.SupplierOrgId, Day = RomeCalendar.DateInRome(r.Start), r.Refused }).GroupBy(r => (r.SupplierOrgId, r.Day.DayOfWeek)))
        {
            // Three requests refused for the same Monday are one Monday.
            var days = group.GroupBy(r => r.Day).Select(day => day.All(r => r.Refused)).ToList();
            var refused = days.Count(day => day);
            if (refused < AgentMemoryRules.CasesToPropose || refused < days.Count * options.Value.HabitShare)
                continue;

            var day = AgentMemoryVocabulary.DayTopic(group.Key.DayOfWeek);
            await memory.ProposeAsync(
                orgId,
                new AgentMemoryObservation(
                    AgentMemoryScope.Supplier,
                    AgentMemorySubjectTypes.Supplier,
                    group.Key.SupplierOrgId,
                    AgentMemoryKey.Noticed([day, AgentMemoryVocabulary.Work], AgentMemoryKey.No),
                    AgentMemoryValue.Noticed(AgentMemoryCodes.SupplierDayOff, Facts((DayFact, day), (CasesFact, Number(refused)), (TotalFact, Number(days.Count)))),
                    refused),
                ct);
        }
    }

    private async Task CheckOutTimesAsync(Guid orgId, DateTime since, CancellationToken ct)
    {
        var agreed = await AgreedStayTimes.ConfirmedTimes(db.GuestHostExtraOrders.Where(o => o.OrgId == orgId && o.CreatedAt >= since && o.AgreedCalendar == GuestHostExtraCalendar.LateCheckOut))
            .ToListAsync(ct);
        if (agreed.Count < AgentMemoryRules.CasesToPropose)
            return;

        var bookingIds = agreed.Select(order => order.BookingId).Distinct().ToList();
        var houses = await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId && bookingIds.Contains(b.Id))
            .ToDictionaryAsync(b => b.Id, b => b.PropertyId, ct);
        foreach (var house in agreed.Where(order => houses.ContainsKey(order.BookingId)).GroupBy(order => houses[order.BookingId]))
        {
            var latest = house.GroupBy(order => order.BookingId).Select(stay => stay.Max(order => order.Time)).ToList();
            var usual = latest.GroupBy(time => time).OrderByDescending(group => group.Count()).ThenBy(group => group.Key).First();
            if (usual.Count() < AgentMemoryRules.CasesToPropose || usual.Count() < latest.Count * options.Value.HabitShare)
                continue;

            var time = usual.Key.ToString("HH:mm", CultureInfo.InvariantCulture);
            await memory.ProposeAsync(
                orgId,
                new AgentMemoryObservation(
                    AgentMemoryScope.Property,
                    AgentMemorySubjectTypes.Property,
                    house.Key,
                    AgentMemoryKey.Noticed([AgentMemoryVocabulary.CheckOut], time),
                    AgentMemoryValue.Noticed(AgentMemoryCodes.CheckOutTime, Facts((TimeFact, time), (CasesFact, Number(usual.Count())))),
                    usual.Count()),
                ct);
        }
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static Dictionary<string, string> Facts(params (string Name, string Value)[] facts) => facts.ToDictionary(fact => fact.Name, fact => fact.Value, StringComparer.Ordinal);
}
