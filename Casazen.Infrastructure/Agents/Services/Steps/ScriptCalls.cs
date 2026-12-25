using System.Text;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Steps;

/// <summary>The calls of one execution of a script, with what the executions before it were told.</summary>
internal sealed class ScriptCalls(AgentScriptMemory memory, int maxReadBytes, Func<CancellationToken, Task>? save)
{
    private int _savedReads = memory.Wrote ? memory.Reads.Count : -1;

    // The same answer as before, also when the case changed since: another answer could send the script another way, past what it already did.
    public async Task<AgentToolResult> ReadAsync(string key, Func<Task<AgentToolResult>> readAsync)
    {
        if (memory.Reads.TryGetValue(key, out var known))
            return new AgentToolResult(known.Outcome, known.ReasonCode, known.Output, Evidence: known.Evidence);

        var read = await readAsync();
        memory.ReadBytes += read.Output is { ValueKind: not JsonValueKind.Undefined } output ? Encoding.UTF8.GetByteCount(output.GetRawText()) : 0;
        if (memory.ReadBytes <= maxReadBytes)
            memory.Reads[key] = new AgentScriptRead(read.Outcome, read.ReasonCode, read.Output, read.Evidence);
        return read;
    }

    public async Task<AgentToolResult> WriteAsync(Func<Task<AgentToolResult>> writeAsync, CancellationToken ct)
    {
        if (memory.ReadBytes > maxReadBytes)
            return new AgentToolResult(AgentStepOutcome.Rejected, AgentScriptReasons.ToolResultTooLarge);

        var wrote = memory.Wrote;
        memory.Wrote = true;
        // Before the action and not after it: a restart in between has to find what brought the script here.
        if (save is not null && _savedReads != memory.Reads.Count)
        {
            await save(ct);
            _savedReads = memory.Reads.Count;
        }

        var written = await writeAsync();
        if (written.Outcome is AgentStepOutcome.NeedsConfirmation or AgentStepOutcome.Rejected)
            memory.Wrote = wrote;
        return written;
    }
}
