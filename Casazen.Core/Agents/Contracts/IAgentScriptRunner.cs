using System.Text.Json;

namespace Casazen.Core.Agents.Contracts;

public interface IAgentScriptRunner
{
    Task<AgentScriptResult> RunAsync(AgentScriptRequest request, Func<string, JsonElement, CancellationToken, Task<AgentToolResult>> callTool, CancellationToken ct);
}

/// <summary>
/// The same <paramref name="Now"/> (UTC) and <paramref name="Seed"/> give the script the same dates and the same random numbers: without them a script that starts again would not
/// recognize what it already did.
/// </summary>
public sealed record AgentScriptRequest(string Code, IReadOnlyList<string> AllowedFunctions, JsonElement Input, AgentScriptLimits Limits, DateTime? Now = null, string Seed = "");

public sealed record AgentScriptLimits(int TimeoutMs = 5000, int MemoryMb = 32, int MaxStatements = 200000, int MaxCalls = 50, int MaxOutputBytes = 262144);

public sealed record AgentScriptResult(bool Ok, string ReasonCode, JsonElement? Output, int Calls, int DurationMs)
{
    /// <summary>Where the code stopped, when the engine says it.</summary>
    public AgentScriptPosition? StoppedAt { get; init; }
}

/// <summary>The line counts from one, the column from zero.</summary>
public sealed record AgentScriptPosition(int Line, int Column);
