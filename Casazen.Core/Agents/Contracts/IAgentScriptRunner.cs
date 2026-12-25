using System.Text.Json;

namespace Casazen.Core.Agents.Contracts;

public interface IAgentScriptRunner
{
    Task<AgentScriptResult> RunAsync(AgentScriptRequest request, Func<string, JsonElement, CancellationToken, Task<AgentToolResult>> callTool, CancellationToken ct);
}

public sealed record AgentScriptRequest(string Code, IReadOnlyList<string> AllowedFunctions, JsonElement Input, AgentScriptLimits Limits);

public sealed record AgentScriptLimits(int TimeoutMs = 5000, int MemoryMb = 32, int MaxStatements = 200000, int MaxCalls = 50, int MaxOutputBytes = 262144);

public sealed record AgentScriptResult(bool Ok, string ReasonCode, JsonElement? Output, int Calls, int DurationMs);
