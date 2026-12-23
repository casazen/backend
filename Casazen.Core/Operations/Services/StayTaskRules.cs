using Casazen.Core.Operations.Contracts;

namespace Casazen.Core.Operations.Services;

public static class StayTaskTypes
{
    public const string Identity = "identity";
    public const string ExtraRequest = "extraRequest";
    public const string CheckIn = "checkin";
    public const string Alloggiati = "alloggiati";
    public const string Payment = "payment";
    public const string AccessCode = "accessCode";
    public const string Cleaning = "cleaning";
    public const string Conflict = "conflict";

    public static IReadOnlyList<string> All { get; } = [Identity, ExtraRequest, CheckIn, Alloggiati, Payment, AccessCode, Cleaning, Conflict];
}

public enum StayTaskWho
{
    All,
    Me,
    Guest,
}

public sealed record StayTask(
    string Id,
    string Type,
    StayBookingHeader Booking,
    DateTime? DueAt,
    StayActor Actor,
    bool ArrivalBlocked,
    StayStepText Text,
    Guid? RefId);

public sealed record StayTaskDay(DateOnly Day, IReadOnlyList<StayTask> Tasks);

public sealed record StayTaskCounts(int All, int Me, int Guest, IReadOnlyDictionary<string, int> ByType);

public sealed record StayTaskPage(DateOnly From, DateOnly To, StayTaskCounts Counts, IReadOnlyList<StayTaskDay> Days);

public static class StayTaskRules
{
    public const int DefaultDays = 14;
    public const int MaxDays = 62;

    /// <summary>The send to Alloggiati Web, not the notice to a Swiss canton that shares its type.</summary>
    public static bool IsAlloggiatiSend(StayTask task) =>
        task.Type == StayTaskTypes.Alloggiati && task.Text.Code.StartsWith("alloggiati_", StringComparison.Ordinal);

    public static IEnumerable<StayTask> FromJourney(StayJourneyEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Booking.Cancelled)
            yield break;
        foreach (var step in entry.Journey.Steps)
        {
            if (step.Task is not { } type || step.Actor is not { } actor || step.State is StayStepState.Done or StayStepState.Scheduled or StayStepState.NotRequired)
                continue;
            yield return new StayTask($"{type}:{entry.Booking.BookingId}", type, entry.Booking, step.DueAt, actor, entry.Journey.ArrivalBlocked, step.Text, null);
        }
    }

    public static StayTaskPage Page(
        DateOnly from, DateOnly to, IEnumerable<StayTask> tasks, StayTaskWho who, IReadOnlySet<string>? types)
    {
        var all = tasks.ToList();
        var counts = new StayTaskCounts(
            all.Count,
            all.Count(t => t.Actor == StayActor.Host),
            all.Count(t => t.Actor == StayActor.Guest),
            StayTaskTypes.All.ToDictionary(type => type, type => all.Count(t => t.Type == type)));
        var shown = all
            .Where(t => who switch
            {
                StayTaskWho.Me => t.Actor == StayActor.Host,
                StayTaskWho.Guest => t.Actor == StayActor.Guest,
                _ => true,
            })
            .Where(t => types is null || types.Count == 0 || types.Contains(t.Type));
        var days = shown
            .GroupBy(t => t.Booking.Arrival)
            .OrderBy(g => g.Key)
            .Select(g => new StayTaskDay(g.Key, g
                .OrderByDescending(t => t.ArrivalBlocked)
                .ThenBy(t => t.DueAt ?? DateTime.MaxValue)
                .ThenBy(t => t.Id, StringComparer.Ordinal)
                .ToList()))
            .ToList();
        return new StayTaskPage(from, to, counts, days);
    }
}
