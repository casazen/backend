using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Contracts;

/// <summary>The flows CasaZen already knows how to do, for who would rather choose one than write it in words. The AI is never asked.</summary>
public interface IAgentReadyFlows
{
    /// <summary>Only the ones this person could switch on as they are.</summary>
    Task<IReadOnlyList<AgentReadyFlow>> ListAsync(Guid orgId, string userId, CancellationToken ct);

    /// <summary>Opens a request that already has its draft: from there on it is tried, changed with words and switched on like any other.</summary>
    Task<AgentRequestView> StartAsync(Guid orgId, string userId, string key, CancellationToken ct);
}

public sealed record AgentReadyFlow(string Key, string Name, string Description, IReadOnlyList<AgentStepKind> Kinds, bool UsesAi);
