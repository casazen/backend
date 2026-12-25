namespace Casazen.Core.Routines.Models;

/// <summary>
/// A routine run as a step of an agent flow. <paramref name="EventId"/> is the key of the event when an event started the flow: the same key the routine uses by itself, so
/// the two never do the same work.
/// </summary>
public sealed record RoutineAgentCall(Guid OrgId, Guid RoutineId, string EventId, object Payload, Guid AgentRunId);
