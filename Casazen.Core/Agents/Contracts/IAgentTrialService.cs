using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>Runs a flow on real cases with no effect: nothing is written, sent or remembered.</summary>
public interface IAgentTrialService
{
    Task<AgentTrial> TryAsync(Guid orgId, string userId, Guid flowId, Guid? subjectId, CancellationToken ct);

    /// <summary>The same trial for a flow that nobody saved: a new one, or the next version of one that is there.</summary>
    Task<AgentTrial> TryDraftAsync(Guid orgId, string userId, AgentTrialDraft draft, CancellationToken ct);
}

/// <param name="FlowId">The flow this is the next version of: its limit and its owner count, and its houses unless <paramref name="ChangesHouses"/>.</param>
/// <param name="PropertyIds">The houses of the draft; <c>null</c> for all.</param>
public sealed record AgentTrialDraft(string Name, AgentFlowDefinition Definition, IReadOnlyList<AgentScriptDraft> Scripts, Guid? FlowId = null, IReadOnlyList<Guid>? PropertyIds = null, bool ChangesHouses = false)
{
    /// <summary>The versions of the functions to try it with; <c>null</c> for the latest ones, the same a new version of the flow is saved with.</summary>
    public IReadOnlyDictionary<string, int>? ToolVersions { get; init; }

    public string TokenPurpose { get; init; } = AgentTokenPurposes.Agents;

    /// <summary>The moment the trial pretends to be in; two versions are compared at the same one.</summary>
    public DateTime? At { get; init; }

    /// <summary>The cases to try it on; <c>null</c> for the last ones. Those out of the reach of who tries are left out.</summary>
    public IReadOnlyList<AgentSubject>? Subjects { get; init; }

    /// <summary>Only what the code can do without the AI: the trial stops where the AI would be asked, and costs nothing.</summary>
    public bool OnlyCode { get; init; }

    /// <summary>Keeps what the scripts would have done, for who compares two versions.</summary>
    public AgentTrialRecorder? Recorder { get; init; }
}

public sealed record AgentTrial(IReadOnlyList<AgentTrialCase> Cases);

/// <summary><paramref name="StepKey"/> is where the case stopped, when it did not reach the end.</summary>
public sealed record AgentTrialCase(AgentSubject Subject, AgentSubjectLabel? Label, AgentTrialOutcome Outcome, string ReasonCode, IReadOnlyDictionary<string, string> Facts, string? StepKey)
{
    /// <summary>Where the script of the step stopped.</summary>
    public AgentScriptPosition? StoppedAt { get; init; }
}

public enum AgentTrialOutcome
{
    Ok,
    Ask,
    Fail,
}
