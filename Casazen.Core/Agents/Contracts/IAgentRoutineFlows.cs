using Casazen.Core.Entities;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// The flow every routine has. The routine is the only source: its flow takes from it the name, the state and the trial, and is written again whenever the routine changes.
/// With the engine off nothing is read or written here, but for the flows a deleted routine leaves behind.
/// </summary>
public interface IAgentRoutineFlows
{
    /// <summary>Gives a flow to the routines that have none and puts the others in line. It writes only when something is out of line, so it can be called by every read.</summary>
    Task EnsureAsync(Guid orgId, CancellationToken ct);

    /// <summary>Puts the flows in line inside the transaction of the caller, which holds the lock of the flows of the organization.</summary>
    Task AlignAsync(Guid orgId, CancellationToken ct);

    /// <summary>Makes a change to the routines and to their flows as one. <paramref name="userId"/> is who creates the routine, when the change creates one.</summary>
    Task<T> FollowAsync<T>(Guid orgId, string? userId, Func<Task<T>> change, CancellationToken ct);

    /// <summary>Stages what the removal of a routine does to its flow, on the context of the caller.</summary>
    /// <exception cref="Casazen.Core.Exceptions.DomainConflictException"><c>agent_routine_in_use</c>: a flow with other steps works with it.</exception>
    Task LeaveAsync(Routine routine, CancellationToken ct);

    /// <summary>With the engine on, only who made a routine and the administrators change it. A routine nobody signed belongs to the administrators.</summary>
    Task EnsureEditableAsync(Guid orgId, string userId, Guid routineId, CancellationToken ct);
}
