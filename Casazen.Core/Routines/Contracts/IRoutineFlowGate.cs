using Casazen.Core.Entities;

namespace Casazen.Core.Routines.Contracts;

/// <summary>
/// Whether an agent flow has taken the start of a routine. The engine of the routines asks before it runs one, so the same event does the work once: in the flow or by itself.
/// </summary>
public interface IRoutineFlowGate
{
    Task<RoutineStart> StartOfAsync(Routine routine, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts the flow on the case of the event. False when the flow cannot take this event and the routine has to do its work by itself, so the event is not lost.
    /// </summary>
    Task<bool> StartFlowAsync(Routine routine, string eventId, IReadOnlyDictionary<string, object?> payload, CancellationToken cancellationToken = default);
}

public enum RoutineStart
{
    ByItself,

    /// <summary>The event of the routine starts the flow, whose first step is the routine.</summary>
    WithItsFlow,

    /// <summary>The routine waits for the flow to reach it: its own event starts nothing.</summary>
    OnlyInsideFlow,
}
