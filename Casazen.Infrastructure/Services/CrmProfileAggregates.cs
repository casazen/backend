using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The totals stored on a CRM profile, computed from the non-cancelled bookings of its guests and the history that has no booking (the imported
/// stays and the properties linked without a booking). One computation for the sync, the merge, the erasure and the nightly reconcile, so they
/// can never disagree.
/// </summary>
internal static class CrmProfileAggregates
{
    public const int MaxPropertyIds = 50;

    public sealed record BookingFact(Guid PropertyId, BookingStatus Status, DateTime CheckInDate, DateTime CheckOutDate, DateTime? NoShowAt, decimal TotalPrice);

    public sealed record Expected(int TotalStays, decimal TotalSpend, DateTime FirstStayAt, DateTime LastStayAt, string PropertyIdsJson, int PropertyCount, bool Capped);

    public static async Task<ILookup<Guid, BookingFact>> FactsByProfileAsync(
        AppDbContext db,
        Guid orgId,
        IReadOnlyCollection<Guid> profileIds,
        IReadOnlyCollection<Guid> excludedGuestIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(profileIds);
        ArgumentNullException.ThrowIfNull(excludedGuestIds);

        if (profileIds.Count == 0)
            return Array.Empty<(Guid, BookingFact)>().ToLookup(row => row.Item1, row => row.Item2);

        var ids = profileIds.Distinct().ToList();
        var excluded = excludedGuestIds.Distinct().ToList();
        var rows = await db.Bookings
            .AsNoTracking()
            .Where(b => b.OrgId == orgId
                && b.Status != BookingStatus.Cancelled
                && b.Guest.GuestCrmProfileId != null
                && ids.Contains(b.Guest.GuestCrmProfileId.Value)
                && !excluded.Contains(b.GuestId))
            .Select(b => new
            {
                ProfileId = b.Guest.GuestCrmProfileId!.Value,
                b.PropertyId,
                b.Status,
                b.CheckInDate,
                b.CheckOutDate,
                b.NoShowAt,
                b.TotalPrice,
            })
            .ToListAsync(cancellationToken);

        return rows.ToLookup(
            row => row.ProfileId,
            row => new BookingFact(row.PropertyId, row.Status, row.CheckInDate, row.CheckOutDate, row.NoShowAt, row.TotalPrice));
    }

    public static Expected Compute(IReadOnlyCollection<BookingFact> bookings, GuestCrmProfile profile, DateTime today)
    {
        ArgumentNullException.ThrowIfNull(bookings);
        ArgumentNullException.ThrowIfNull(profile);

        var stays = bookings
            .Where(b => b.Status != BookingStatus.Cancelled && GuestMatchRules.IsStay(b.Status, b.CheckOutDate, b.NoShowAt, today))
            .ToList();
        var imported = Math.Max(profile.ImportedStays, 0);

        var firsts = stays.Select(s => AsUtc(s.CheckInDate)).ToList();
        var lasts = firsts.ToList();
        if (imported > 0 && (profile.ImportedFirstStayAt ?? profile.ImportedLastStayAt) is { } importedFirst)
            firsts.Add(AsUtc(importedFirst));
        if (imported > 0 && (profile.ImportedLastStayAt ?? profile.ImportedFirstStayAt) is { } importedLast)
            lasts.Add(AsUtc(importedLast));

        var totalStays = stays.Count + imported;
        var first = totalStays > 0 && firsts.Count > 0 ? firsts.Min() : profile.CreatedAt;
        var last = totalStays > 0 && lasts.Count > 0 ? lasts.Max() : profile.CreatedAt;

        var propertyIds = bookings
            .Where(b => b.Status != BookingStatus.Cancelled)
            .Select(b => b.PropertyId)
            .Concat(ParseIds(profile.LinkedPropertyIdsJson))
            .Where(id => id != Guid.Empty)
            .Distinct()
            .Order()
            .ToList();
        var count = propertyIds.Count;
        if (count > MaxPropertyIds)
            propertyIds = propertyIds.Take(MaxPropertyIds).ToList();

        return new Expected(totalStays, stays.Sum(s => s.TotalPrice), first, last, JsonSerializer.Serialize(propertyIds), count, count > MaxPropertyIds);
    }

    public static bool Apply(GuestCrmProfile profile, Expected expected, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(expected);

        if (!Differs(profile, expected))
            return false;

        profile.TotalStays = expected.TotalStays;
        profile.TotalSpend = expected.TotalSpend;
        profile.FirstStayAt = expected.FirstStayAt;
        profile.LastStayAt = expected.LastStayAt;
        profile.PropertyIdsJson = expected.PropertyIdsJson;
        profile.UpdatedAt = now;
        return true;
    }

    public static bool Differs(GuestCrmProfile profile, Expected expected) =>
        profile.TotalStays != expected.TotalStays
        || profile.TotalSpend != expected.TotalSpend
        || profile.FirstStayAt != expected.FirstStayAt
        || profile.LastStayAt != expected.LastStayAt
        || !string.Equals(profile.PropertyIdsJson, expected.PropertyIdsJson, StringComparison.Ordinal);

    public static List<Guid> ParseIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<Guid>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string AddId(string? json, Guid id)
    {
        var ids = ParseIds(json);
        if (ids.Contains(id) || ids.Count >= MaxPropertyIds)
            return JsonSerializer.Serialize(ids.Distinct().Order().ToList());

        ids.Add(id);
        return JsonSerializer.Serialize(ids.Distinct().Order().ToList());
    }

    public static string UnionIds(string? first, string? second) =>
        JsonSerializer.Serialize(ParseIds(first).Concat(ParseIds(second)).Where(id => id != Guid.Empty).Distinct().Order().Take(MaxPropertyIds).ToList());

    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
