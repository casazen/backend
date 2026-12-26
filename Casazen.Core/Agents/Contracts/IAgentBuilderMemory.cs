namespace Casazen.Core.Agents.Contracts;

/// <summary>What the Builder learned from the organization, for who wants to read it and to take it away. It is listed among the solutions of the memory, and is there also with the Builder off.</summary>
public interface IAgentBuilderMemory
{
    /// <summary>Only what comes from the flows and the houses this person can open.</summary>
    Task<IReadOnlyList<AgentMemoryView>> ListAsync(Guid orgId, string userId, AgentMemoryFilter filter, CancellationToken ct);

    /// <summary><c>false</c> when it is not something the Builder learned, or this person does not see it.</summary>
    Task<bool> DeleteAsync(Guid orgId, string userId, Guid id, CancellationToken ct);
}
