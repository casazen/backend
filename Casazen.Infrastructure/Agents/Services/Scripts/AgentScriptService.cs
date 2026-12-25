using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;

namespace Casazen.Infrastructure.Agents.Services.Scripts;

public sealed class AgentScriptService(IAgentScriptAnalyzer analyzer, IAgentScriptRunner runner) : IAgentScriptService
{
    public async Task<AgentScriptExecution> ExecuteAsync(AgentScriptRequest request, AgentScriptToolCall callTool, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(callTool);

        var analysis = analyzer.Analyze(request.Code, request.AllowedFunctions);
        if (!analysis.Ok)
            return new AgentScriptExecution(new AgentScriptResult(false, AgentScriptReasons.AnalysisFailed, null, 0, 0), analysis, []);

        var calls = new List<AgentScriptCallRecord>();
        var repetitions = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = await runner.RunAsync(request, CallAsync, ct);
        return new AgentScriptExecution(result, analysis, calls);

        async Task<AgentToolResult> CallAsync(string tool, JsonElement input, CancellationToken token)
        {
            var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tool + "\n" + input.GetRawText())))[..32];
            var repetition = repetitions[fingerprint] = repetitions.GetValueOrDefault(fingerprint) + 1;
            var call = new AgentScriptCall(tool, $"{fingerprint}.{repetition}", input);
            var toolResult = await callTool(call, token);
            calls.Add(new AgentScriptCallRecord(call, toolResult));
            return toolResult;
        }
    }
}
