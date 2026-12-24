using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;

namespace Casazen.Core.Routines.Services;

public enum StayChangeKind
{
    Extend,
    Shorten,
    Move,
    Guests,
}

/// <param name="MaxExtraNights">None is no limit.</param>
/// <param name="MaxPriceDrop">In the currency of the booking. A drop may become a refund, so none written means none allowed.</param>
public sealed record StayChangeLimits(IReadOnlyList<StayChangeKind> Kinds, int? MaxExtraNights = null, int MaxPriceDrop = 0);

/// <summary>What a routine may apply without a person: only the kinds of change the host named, within the host's limits.</summary>
public static class StayChangeRules
{
    public const int MaxNights = 365;
    public const int MaxAmount = 100_000;

    public static StayChangeLimits? Read(RoutineAction action)
    {
        ArgumentNullException.ThrowIfNull(action);

        return KindsOf(action) is { Count: > 0 } kinds
               && TryWhole(action, "maxExtraNights", 1, MaxNights, out var nights)
               && TryWhole(action, "maxPriceDrop", 0, MaxAmount, out var drop)
            ? new StayChangeLimits(kinds, nights, drop ?? 0)
            : null;
    }

    public static IReadOnlyList<StayChangeKind> KindsOf(GuestStayChange change)
    {
        ArgumentNullException.ThrowIfNull(change);

        var kinds = new List<StayChangeKind>();
        var arrival = change.Arrival.Date.CompareTo(change.OriginalArrival.Date);
        var departure = change.Departure.Date.CompareTo(change.OriginalDeparture.Date);
        if (arrival != 0 || departure != 0)
            kinds.Add(arrival <= 0 && departure >= 0 ? StayChangeKind.Extend : arrival >= 0 && departure <= 0 ? StayChangeKind.Shorten : StayChangeKind.Move);
        if (change.Adults + change.ChildrenAges.Length != change.OriginalGuests || change.ChildrenAges.Length != change.OriginalChildren)
            kinds.Add(StayChangeKind.Guests);
        return kinds;
    }

    public static bool Allows(StayChangeLimits limits, GuestStayChange change)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(change);

        var kinds = KindsOf(change);
        var extraNights = Nights(change.Arrival, change.Departure) - Nights(change.OriginalArrival, change.OriginalDeparture);
        return kinds.Count > 0
               && kinds.All(limits.Kinds.Contains)
               && (limits.MaxExtraNights is not { } most || extraNights <= most)
               && change.OriginalTotal - change.ProposedTotal <= limits.MaxPriceDrop;
    }

    /// <summary>The stays whose guest may ask for a change in the portal.</summary>
    public static bool IsOpen(Booking booking, DateTime today)
    {
        ArgumentNullException.ThrowIfNull(booking);

        return booking.Source == BookingSource.Direct && booking.Status == BookingStatus.Confirmed && booking.NoShowAt is null && booking.CheckInDate.Date >= today;
    }

    private static int Nights(DateTime arrival, DateTime departure) => (departure.Date - arrival.Date).Days;

    private static List<StayChangeKind>? KindsOf(RoutineAction action)
    {
        if (!action.Config.TryGetValue("kinds", out var list) || list.ValueKind != JsonValueKind.Array)
            return null;

        var kinds = new List<StayChangeKind>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || Named(item.GetString()) is not { } kind)
                return null;
            if (!kinds.Contains(kind))
                kinds.Add(kind);
        }

        return kinds;
    }

    public static StayChangeKind? Named(string? name) =>
        Enum.GetValues<StayChangeKind>().Where(kind => kind.ToString() == name).Select(kind => (StayChangeKind?)kind).FirstOrDefault();

    private static bool TryWhole(RoutineAction action, string name, int min, int max, out int? value)
    {
        value = null;
        if (!action.Config.ContainsKey(name))
            return true;
        if (!action.TryGetInt(name, out var number) || number < min || number > max)
            return false;

        value = number;
        return true;
    }
}
