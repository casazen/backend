using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Casazen.Infrastructure.Ross1000;

public sealed record Ross1000Preview(string Hash, int Arrivals, int Departures, string State, int Accepted, int Rejected, IReadOnlyList<Ross1000RecordOutcome> Records);
public sealed record Ross1000Ledger(DateOnly Day, string Hash, string State, int Accepted, int Rejected, string RecordKeys, string Outcomes);
public sealed partial class Ross1000DayService(AppDbContext db, IRoss1000DirectRoute route, IConfiguration configuration,
    Ross1000Client client, TimeProvider clock, IHostEnvironment environment)
{
    public static bool IsEnabled(IConfiguration configuration, IHostEnvironment environment) =>
        environment.IsProduction() && configuration.GetValue<bool>("Ross1000:Enabled");

    public async Task<Ross1000Preview> RunAsync(Guid org, Guid property, DateOnly day, Ross1000Capacity capacity,
        string? confirmedHash, CancellationToken ct)
    {
        var area = await RequireSupportedAsync(org, property, ct);
        var enabled = IsEnabled(configuration, environment);
        if (confirmedHash != null && !enabled) throw new Ross1000Problem("disabled");
        await using var guard = confirmedHash == null ? null : await PropertyIstatCredentialsService.LockAsync(db, property, ct);
        var first = await route.EffectiveFromAsync(org, property, ct);
        if ((confirmedHash != null && (!first.HasValue || day < first)) || day > clock.TodayInRomeAsDateOnly()) throw new Ross1000Problem("route_or_day");
        var credentials = await db.PropertyIstatCredentials.AsNoTracking().SingleOrDefaultAsync(c => c.PropertyId == property && c.OrgId == org, ct);
        var structure = StructureCode(credentials, sending: confirmedHash != null);
        if (string.IsNullOrWhiteSpace(structure)) throw new Ross1000Problem("credentials_missing");
        var stays = await StaysAsync(org, property, day, day, ct);
        var previous = (await LedgerAsync(org, property, day, day, ct)).SingleOrDefault();
        var (movement, preview, settled) = Evaluate(day, capacity, structure, first, enabled, stays, previous);
        if (confirmedHash == null || settled) return preview;
        if (confirmedHash != movement.Hash) throw new Ross1000Problem("preview_changed");

        string keys = string.Join(',', movement.RecordKeys);
        int claimed = previous == null
            ? await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Ross1000Days" ("OrgId","PropertyId","Day","Hash","State","RecordKeys")
                VALUES ({org},{property},{day},{movement.Hash},'sending',{keys}) ON CONFLICT DO NOTHING
                """, ct)
            : await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "Ross1000Days" SET "State" = 'sending', "Hash" = {movement.Hash}, "RecordKeys" = {keys}, "Outcomes" = '[]', "Accepted" = 0, "Rejected" = 0, "UpdatedAt" = now()
                WHERE "OrgId" = {org} AND "PropertyId" = {property} AND "Day" = {day}
                  AND "Hash" = {previous.Hash} AND "State" = {previous.State}
                """, ct);
        if (claimed != 1) throw new Ross1000Problem("already_processing");

        await StoreCapacityAsync(org, property, day, capacity, ct);
        var result = await client.SendAsync(area.Address!, credentials!, movement, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "Ross1000Days" SET "State" = {result.State}, "Accepted" = {result.Accepted},
                "Rejected" = {result.Rejected}, "Outcomes" = {JsonSerializer.Serialize(result.Records)}, "UpdatedAt" = now()
            WHERE "OrgId" = {org} AND "PropertyId" = {property} AND "Day" = {day} AND "Hash" = {movement.Hash} AND "State" = 'sending'
            """, CancellationToken.None);
        return PreviewOf(movement, result.State, result.Accepted, result.Rejected, result.Records);
    }

    private async Task<Ross1000Area> RequireSupportedAsync(Guid org, Guid property, CancellationToken ct)
    {
        var area = await Ross1000Areas.From(configuration).OfPropertyAsync(db, org, property, ct);
        return area is { Status: Ross1000AreaStatus.Verified }
            ? area
            : throw new Ross1000Problem("unsupported", area?.Status ?? Ross1000AreaStatus.NoAddress);
    }

    private string? StructureCode(PropertyIstatCredentials? credentials, bool sending)
    {
        // A local developer can preview fixture stays without storing dummy portal credentials.
        // The send gate always rejects Development and Testing, including when LocalPreview is enabled.
        var localPreview = !sending && (environment.IsDevelopment() || environment.IsEnvironment("Testing")) &&
            configuration.GetValue<bool>("Ross1000:LocalPreview");
        return localPreview ? "CASAZEN-LOCAL" : credentials?.StructureCode;
    }

    private static (DateTime Start, DateTime End) RomeDays(DateOnly from, DateOnly to) =>
        (RomeCalendar.ToUtc(from, TimeOnly.MinValue, RomeCalendar.TimeZone), RomeCalendar.ToUtc(to.AddDays(1), TimeOnly.MinValue, RomeCalendar.TimeZone));

    private static (DateTime Start, DateTime End) StoredDays(DateOnly from, DateOnly to) =>
        (from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));

    private async Task<List<Booking>> StaysAsync(Guid org, Guid property, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (start, end) = RomeDays(from, to);
        var (storedStart, storedEnd) = StoredDays(from, to);
        return await db.Bookings.AsNoTracking().Where(b => b.OrgId == org && b.PropertyId == property &&
                b.NoShowAt == null && (b.Status == BookingStatus.CheckedIn || b.Status == BookingStatus.CheckedOut))
            .Where(b => (b.ArrivedAt < end && (b.CheckedOutAt == null || b.CheckedOutAt >= start)) ||
                (b.ArrivedAt == null && (b.CheckInDate >= storedStart && b.CheckInDate < storedEnd || b.CheckedOutAt >= start && b.CheckedOutAt < end)) ||
                (b.Status == BookingStatus.CheckedOut && b.CheckedOutAt == null && b.CheckOutDate >= storedStart && b.CheckOutDate < storedEnd))
            .Include(b => b.StayGuests).AsSplitQuery().ToListAsync(ct);
    }

    private Task<List<Ross1000Ledger>> LedgerAsync(Guid org, Guid property, DateOnly from, DateOnly to, CancellationToken ct) =>
        db.Database.SqlQuery<Ross1000Ledger>($"""
            SELECT "Day", "Hash", "State", "Accepted", "Rejected", "RecordKeys", "Outcomes" FROM "Ross1000Days"
            WHERE "OrgId" = {org} AND "PropertyId" = {property} AND "Day" >= {from} AND "Day" <= {to}
            """).ToListAsync(ct);

    private static bool LacksActualDate(Booking b, DateOnly day)
    {
        var (start, end) = RomeDays(day, day);
        var (storedStart, storedEnd) = StoredDays(day, day);
        return (b.ArrivedAt == null && (b.CheckInDate >= storedStart && b.CheckInDate < storedEnd || b.CheckedOutAt >= start && b.CheckedOutAt < end)) ||
            (b.Status == BookingStatus.CheckedOut && b.CheckedOutAt == null && b.CheckOutDate >= storedStart && b.CheckOutDate < storedEnd);
    }

    private static Ross1000Preview PreviewOf(Ross1000Movement movement, string state, int accepted = 0, int rejected = 0,
        IReadOnlyList<Ross1000RecordOutcome>? records = null) =>
        new(movement.Hash, movement.Arrivals, movement.Departures, state, accepted, rejected, records ?? []);

    /// <summary>What a day says now, by the one rule of the single day, of the month and of the send. Settled: the day must not be sent again.</summary>
    private static (Ross1000Movement Movement, Ross1000Preview Preview, bool Settled) Evaluate(DateOnly day, Ross1000Capacity capacity,
        string structure, DateOnly? first, bool enabled, IReadOnlyCollection<Booking> stays, Ross1000Ledger? previous)
    {
        if (stays.Any(b => LacksActualDate(b, day))) throw new Ross1000Problem("missing_actual_date");
        var movement = Ross1000MovementBuilder.Build(structure, day, first ?? DateOnly.MinValue, capacity, stays);
        var savedOutcomes = previous == null ? [] : JsonSerializer.Deserialize<List<Ross1000RecordOutcome>>(previous.Outcomes) ?? [];
        // What went out on the site of the region is a whole month: a single day of it is never sent again from here.
        if (previous != null && (previous.RecordKeys == Ross1000States.SentOnSite || previous.State is "sending" or "unknown" or "partial"))
            return (movement, PreviewOf(movement, Ross1000States.OfDay(previous.State), previous.Accepted, previous.Rejected, savedOutcomes), true);
        if (previous?.State == "accepted")
        {
            if (previous.Hash == movement.Hash) return (movement, PreviewOf(movement, "accepted", previous.Accepted, 0, savedOutcomes), true);
            if (previous.RecordKeys.Split(',', StringSplitOptions.RemoveEmptyEntries).Except(movement.RecordKeys).Any())
                throw new Ross1000Problem("manual_correction");
        }

        if (!enabled || !first.HasValue || day < first) return (movement, PreviewOf(movement, "preview_only"), false);
        return (movement, PreviewOf(movement, previous?.Hash == movement.Hash ? previous.State : previous?.State == "accepted" ? "correction" : "ready"), false);
    }
}
