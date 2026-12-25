using System.Text.Json;

namespace Casazen.Core.Agents.Contracts;

/// <summary>Checks a script and runs it, keeping what it called. It knows nothing of runs, permissions or storage: whoever runs the step gives the way to call a tool.</summary>
public interface IAgentScriptService
{
    Task<AgentScriptExecution> ExecuteAsync(AgentScriptRequest request, AgentScriptToolCall callTool, CancellationToken ct);
}

public delegate Task<AgentToolResult> AgentScriptToolCall(AgentScriptCall call, CancellationToken ct);

/// <summary>
/// <paramref name="Key"/> depends on the tool, its input and how many times the script already made the same call. A script that starts again after a confirmation
/// meets the calls it already made with the same key, even when others came or went in the meantime: added to the key of the step it prevents doing them twice.
/// </summary>
public sealed record AgentScriptCall(string Tool, string Key, JsonElement Input);

public sealed record AgentScriptCallRecord(AgentScriptCall Call, AgentToolResult Result);

public sealed record AgentScriptExecution(AgentScriptResult Result, AgentScriptAnalysis Analysis, IReadOnlyList<AgentScriptCallRecord> Calls)
{
    /// <summary>The call that waits for a person: the script stopped there and has to run again after the answer.</summary>
    public AgentScriptCallRecord? AwaitingConfirmation =>
        Result.ReasonCode == AgentScriptReasons.NeedsConfirmation ? Calls.LastOrDefault() : null;
}
