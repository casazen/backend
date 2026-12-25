using System.Text.Json;
using Casazen.Core.Agents.Contracts;

namespace Casazen.Core.Agents.Models;

/// <summary>
/// What the scripts of a trial would have done, in the order they would have done it, and what they gave back: two versions of a flow are the same only if this is. Every step works in a
/// scope of its own, so who starts the trial hands this over with it.
/// </summary>
public sealed class AgentTrialRecorder
{
    private readonly List<AgentTrialWrite> _writes = [];
    private readonly List<AgentTrialRun> _runs = [];

    public IReadOnlyList<AgentTrialWrite> Writes => _writes;

    public IReadOnlyList<AgentTrialRun> Runs => _runs;

    public void Add(AgentTrialWrite write) => _writes.Add(write);

    public void Add(AgentTrialRun run) => _runs.Add(run);
}

public sealed record AgentTrialWrite(Guid SubjectId, string StepKey, string Tool, JsonElement Input, AgentConfirmationRequest? Request);

/// <summary>A script that reached its end.</summary>
public sealed record AgentTrialRun(Guid SubjectId, string StepKey, JsonElement? Output);
