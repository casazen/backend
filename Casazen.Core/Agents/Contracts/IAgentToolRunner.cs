using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Contracts;

public interface IAgentToolRunner
{
    Task<AgentToolResult> RunAsync(string tool, AgentToolCall call, AgentExecutionLimits limits, CancellationToken ct);
}

public sealed record AgentExecutionLimits(int MaxSteps, int MaxTokens, decimal? MaxAmount, string Currency, AgentAutonomy Autonomy, IReadOnlyList<string> AllowedTools, IReadOnlyList<Guid>? PropertyIds)
{
    /// <summary>The version of each function the flow was written with. A function that is not here is used in its latest version.</summary>
    public IReadOnlyDictionary<string, int>? ToolVersions { get; init; }

    public int? VersionOf(string tool) => ToolVersions is { } versions && versions.TryGetValue(tool, out var version) ? version : null;
}
