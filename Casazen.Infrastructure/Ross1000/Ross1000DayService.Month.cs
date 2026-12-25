using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Utilities;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Ross1000;

/// <param name="Present">The guests who sleep there that night.</param>
/// <param name="Capacity">Null for a day sent before CasaZen kept its rooms and beds.</param>
/// <param name="CapacityConfirmed">False while rooms and beds are only proposed from the property.</param>
/// <param name="Problem">Why the day cannot be prepared; null otherwise.</param>
public sealed record Ross1000MonthDay(DateOnly Day, int Arrivals, int Departures, int Present, Ross1000Capacity? Capacity,
    bool CapacityConfirmed, string State, string? Problem, string? Hash, int Accepted, int Rejected);

/// <param name="Configured">The property has a structure code: without it there is nothing to prepare.</param>
/// <param name="CanSend">CasaZen may transmit for this property; otherwise the host uploads the file.</param>
public sealed record Ross1000Month(string Month, bool Configured, bool CanSend, DateTime? CredentialsUpdatedAt, IReadOnlyList<Ross1000MonthDay> Days);

public sealed record Ross1000MonthFile(byte[] Content, string FileName);

public sealed record Ross1000StoredCapacity(DateOnly Day, bool Open, int OccupiedRooms, int AvailableRooms, int AvailableBeds);

public sealed partial class Ross1000DayService
{
    private const string OpenDay = "open";
    private const string ProblemDay = "problem";

    public async Task<Ross1000Month> MonthAsync(Guid org, Guid property, DateOnly month, CancellationToken ct) =>
        (await ReadMonthAsync(org, property, month, ct)).Month;

    /// <summary>The closed days of the month as one file. A day that cannot be prepared stops the file: a hole would tell the Region nothing happened.</summary>
    public async Task<Ross1000MonthFile> FileAsync(Guid org, Guid property, DateOnly month, CancellationToken ct)
    {
        var (read, movements, structure) = await ReadMonthAsync(org, property, month, ct);
        if (!read.Configured || structure == null) throw new Ross1000Problem("credentials_missing");
        var closed = read.Days.Where(d => d.Day < clock.TodayInRomeAsDateOnly()).ToList();
        if (closed.Count == 0) throw new Ross1000Problem("file_empty");
        if (closed.Any(d => !movements.ContainsKey(d.Day))) throw new Ross1000Problem("file_days_incomplete");
        return new Ross1000MonthFile(Ross1000MovementBuilder.File(structure, closed.OrderBy(d => d.Day).Select(d => movements[d.Day])),
            $"ross1000-{read.Month}.xml");
    }

    public async Task SaveCapacityAsync(Guid org, Guid property, DateOnly day, Ross1000Capacity capacity, CancellationToken ct)
    {
        await RequireSupportedAsync(org, property, ct);
        if (day > clock.TodayInRomeAsDateOnly()) throw new Ross1000Problem("route_or_day");
        Ross1000MovementBuilder.Validate(capacity);
        await StoreCapacityAsync(org, property, day, capacity, ct);
    }

    private Task<int> StoreCapacityAsync(Guid org, Guid property, DateOnly day, Ross1000Capacity capacity, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Ross1000DayCapacities" ("OrgId","PropertyId","Day","Open","OccupiedRooms","AvailableRooms","AvailableBeds")
            VALUES ({org},{property},{day},{capacity.Open},{capacity.OccupiedRooms},{capacity.AvailableRooms},{capacity.AvailableBeds})
            ON CONFLICT ("OrgId","PropertyId","Day") DO UPDATE SET "Open" = EXCLUDED."Open", "OccupiedRooms" = EXCLUDED."OccupiedRooms",
                "AvailableRooms" = EXCLUDED."AvailableRooms", "AvailableBeds" = EXCLUDED."AvailableBeds", "UpdatedAt" = now()
            """, ct);

    private async Task<(Ross1000Month Month, Dictionary<DateOnly, Ross1000Movement> Movements, string? Structure)> ReadMonthAsync(
        Guid org, Guid property, DateOnly month, CancellationToken ct)
    {
        await RequireSupportedAsync(org, property, ct);
        var today = clock.TodayInRomeAsDateOnly();
        var from = new DateOnly(month.Year, month.Month, 1);
        if (from > today) throw new Ross1000Problem("route_or_day");
        var lastDay = from.AddMonths(1).AddDays(-1);
        var to = lastDay < today ? lastDay : today;
        var name = from.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var movements = new Dictionary<DateOnly, Ross1000Movement>();

        var credentials = await db.PropertyIstatCredentials.AsNoTracking().SingleOrDefaultAsync(c => c.PropertyId == property && c.OrgId == org, ct);
        var structure = StructureCode(credentials, sending: false);
        if (string.IsNullOrWhiteSpace(structure)) return (new Ross1000Month(name, false, false, credentials?.UpdatedAt, []), movements, null);

        var first = await route.EffectiveFromAsync(org, property, ct);
        var enabled = IsEnabled(configuration, environment);
        var size = await db.Properties.AsNoTracking().Where(p => p.Id == property && p.OrgId == org)
            .Select(p => new { p.Bedrooms, p.MaxGuests }).SingleAsync(ct);
        var rooms = Math.Max(1, size.Bedrooms);
        var beds = Math.Max(rooms, size.MaxGuests);
        var stays = await StaysAsync(org, property, from, to, ct);
        var ledger = (await LedgerAsync(org, property, from, to, ct)).ToDictionary(l => l.Day);
        var saved = (await db.Database.SqlQuery<Ross1000StoredCapacity>($"""
            SELECT "Day", "Open", "OccupiedRooms", "AvailableRooms", "AvailableBeds" FROM "Ross1000DayCapacities"
            WHERE "OrgId" = {org} AND "PropertyId" = {property} AND "Day" >= {from} AND "Day" <= {to}
            """).ToListAsync(ct)).ToDictionary(c => c.Day);

        var days = new List<Ross1000MonthDay>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            var previous = ledger.GetValueOrDefault(day);
            var present = stays.Where(b => SleepsThere(b, day)).Sum(b => b.NumberOfGuests);
            var stored = saved.GetValueOrDefault(day);
            var capacity = stored != null
                ? new Ross1000Capacity(stored.Open, stored.OccupiedRooms, stored.AvailableRooms, stored.AvailableBeds)
                : new Ross1000Capacity(true, present > 0 ? rooms : 0, rooms, beds);
            var arrivals = stays.Where(b => b.ArrivedAt is { } at && RomeCalendar.DateInRome(at) == day).Sum(b => b.NumberOfGuests);
            var departures = stays.Where(b => b.CheckedOutAt is { } at && RomeCalendar.DateInRome(at) == day).Sum(b => b.NumberOfGuests);

            if (previous != null && stored == null)
            {
                days.Add(new(day, arrivals, departures, present, null, false, Ross1000States.OfDay(previous.State), null, null, previous.Accepted, previous.Rejected));
                continue;
            }

            try
            {
                var (movement, preview, _) = Evaluate(day, capacity, structure, first, enabled, stays, previous);
                movements[day] = movement;
                // The day is still going: whoever arrives tonight would be missing from it.
                var state = day == today && previous == null ? OpenDay : preview.State;
                days.Add(new(day, arrivals, departures, present, capacity, stored != null, state, null, preview.Hash, preview.Accepted, preview.Rejected));
            }
            catch (Ross1000Problem problem)
            {
                days.Add(new(day, arrivals, departures, present, capacity, stored != null, day == today && previous == null ? OpenDay : ProblemDay,
                    problem.Message, null, 0, 0));
            }
        }

        return (new Ross1000Month(name, true, enabled && first.HasValue, credentials?.UpdatedAt, days), movements, structure);
    }

    private static bool SleepsThere(Booking booking, DateOnly night) =>
        booking.ArrivedAt is { } arrived && RomeCalendar.DateInRome(arrived) <= night
        && RomeCalendar.DateInRome(booking.CheckedOutAt ?? booking.CheckOutDate) > night;
}
