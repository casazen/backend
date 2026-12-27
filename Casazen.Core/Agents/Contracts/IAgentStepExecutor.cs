using System.Text.Json;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// Runs one step of one kind. The engine calls it under the lock of the case and saves what it returns: an executor writes nothing about the run, never retries by
/// itself, and passes <see cref="AgentStepContext.IdempotencyKey"/> to whatever it calls, because after a restart the same step comes back with the same key.
/// </summary>
public interface IAgentStepExecutor
{
    AgentStepKind Kind { get; }

    Task<AgentStepResult> ExecuteAsync(AgentStepContext context, CancellationToken ct);
}

/// <summary>
/// <paramref name="RunId"/> is <c>null</c> in a trial, where <paramref name="DryRun"/> is always true. <paramref name="Outputs"/> holds what the previous steps
/// returned, by the key of the step. <paramref name="Answer"/> is there when the step comes back after its wait.
/// </summary>
public sealed record AgentStepContext(
    Guid OrgId,
    Guid? RunId,
    Guid FlowId,
    Guid FlowVersionId,
    string FlowName,
    AgentFlowDefinition Definition,
    AgentFlowStep Step,
    AgentSubject Subject,
    string UserId,
    int Number,
    string IdempotencyKey,
    AgentExecutionLimits Limits,
    IReadOnlyDictionary<string, JsonElement> Outputs,
    AgentStepMemory Memory,
    AgentStepAnswer? Answer,
    DateTime Now,
    DateTime Deadline,
    int TokensLeft,
    int AiDecisionsLeft,
    bool DryRun)
{
    /// <summary>The code of the step in the trial of a version that is not saved yet. A real run always reads the saved one.</summary>
    public AgentScriptDraft? Script { get; init; }

    public AgentTrialRecorder? Recorder { get; init; }

    /// <summary>In a trial: a step before this one worked on the job of a supplier. Nothing was sent, so what came of it cannot be told.</summary>
    public bool WorkedOnAJob { get; init; }

    /// <summary>Saves <see cref="Memory"/> before the step is over, for what has to be known after a restart even if the step never ends. <c>null</c> in a trial.</summary>
    public Func<CancellationToken, Task>? SaveMemory { get; init; }

    /// <summary>Which line of the AI credit the step is written on: one of <see cref="AgentTokenPurposes"/>.</summary>
    public string TokenPurpose { get; init; } = AgentTokenPurposes.Agents;
}

public sealed record AgentSubject(string Type, Guid Id, Guid? PropertyId = null, Guid? BookingId = null)
{
    // More than one supplier can work for a stay: the case that the event of a job opens keeps which job it was.
    public Guid? ServiceRequestId { get; init; }

    /// <summary>In a trial of a flow that starts from a late cleaning: the moment CasaZen found the job late. The job is looked at as it was then, whatever happened since.</summary>
    public DateTime? LateAt { get; init; }

    /// <summary>In a trial of a flow with no step that can ask a supplier: whoever asked for the cleaning, it was not the flow, and the requests there were are part of the case.</summary>
    public bool OnlyObserved { get; init; }

    /// <summary>The job of a supplier the case is about, whichever of the two ways the case is kept.</summary>
    public Guid? Job() => ServiceRequestId ?? (Type == AgentSubjectTypes.ServiceRequest ? Id : null);

    /// <summary>The case the event of a supplier's job opens: the stay it is for, and the job itself only when it is for no stay. A trial looks at the same case.</summary>
    public AgentSubject AsItsEventOpens() =>
        Type == AgentSubjectTypes.ServiceRequest && BookingId is { } stay ? new AgentSubject(AgentSubjectTypes.Booking, stay, PropertyId, stay) { ServiceRequestId = Id, LateAt = LateAt } : this;
}

/// <summary>What a wait ended with. <paramref name="Option"/> is <see cref="AgentAnswerOptions.Expired"/> when nobody answered in time.</summary>
public sealed record AgentStepAnswer(AgentWaitKind Kind, string Code, string Option, JsonElement? Value, string? UserId);

public static class AgentAnswerOptions
{
    public const string Approve = "approve";

    public const string Reject = "reject";

    public const string Expired = "expired";

    public const string Event = "event";

    public const string Time = "time";
}

public enum AgentStepProgress
{
    /// <summary>The step is finished.</summary>
    Completed,

    /// <summary>The step did one action and goes on with another one.</summary>
    Again,

    /// <summary>The step chose its next action and did nothing yet: it is not counted as a step.</summary>
    Decided,

    /// <summary>The step waits for <see cref="AgentStepResult.Wait"/>.</summary>
    Suspended,

    /// <summary>The work is refused: the flow goes back where <c>onReject</c> says, or to the person.</summary>
    Rejected,

    Failed,

    /// <summary>A person has to go on.</summary>
    HandOver,
}

public sealed record AgentStepResult(AgentStepProgress Progress, AgentStepOutcome Outcome, string ReasonCode)
{
    /// <summary>What the next steps can read, by the key of this step. Never personal data in clear.</summary>
    public JsonElement? Output { get; init; }

    /// <summary>The facts of the line in the history, as codes and short values.</summary>
    public IReadOnlyDictionary<string, string> Facts { get; init; } = new Dictionary<string, string>();

    public IReadOnlyList<AgentEvidence> Evidence { get; init; } = [];

    public AgentWaitRequest? Wait { get; init; }

    public string? Tool { get; init; }

    public int? ToolVersion { get; init; }

    public JsonElement? Input { get; init; }

    public int Tokens { get; init; }

    public int AiDecisions { get; init; }

    /// <summary>Worth one more try as it is (a service that did not answer), as opposed to a refusal.</summary>
    public bool Transient { get; init; }

    /// <summary>False when the action left everything as it was: three in a row stop the run.</summary>
    public bool Changed { get; init; } = true;

    /// <summary>Where the script of the step stopped.</summary>
    public AgentScriptPosition? StoppedAt { get; init; }

    public static AgentStepResult Done(string reasonCode, JsonElement? output = null) =>
        new(AgentStepProgress.Completed, AgentStepOutcome.Ok, reasonCode) { Output = output };

    public static AgentStepResult Fail(string reasonCode, bool transient = false) =>
        new(AgentStepProgress.Failed, AgentStepOutcome.Failed, reasonCode) { Transient = transient, Changed = false };

    public static AgentStepResult ToPerson(string reasonCode) =>
        new(AgentStepProgress.HandOver, AgentStepOutcome.Failed, reasonCode) { Changed = false };

    public static AgentStepResult Suspend(AgentWaitRequest wait, AgentStepOutcome outcome = AgentStepOutcome.Ok)
    {
        ArgumentNullException.ThrowIfNull(wait);
        return new(AgentStepProgress.Suspended, outcome, wait.Code) { Wait = wait };
    }
}

public sealed record AgentWaitRequest(AgentWaitKind Kind, string Code)
{
    /// <summary>The name of a <c>DomainEventType</c>: the wait ends with the first event of this type about the same case.</summary>
    public string? EventType { get; init; }

    /// <summary>Narrows <see cref="EventType"/> to one entity; without it the event has to be about the booking or the subject of the run.</summary>
    public Guid? EventEntityId { get; init; }

    public DateTime? WakeAt { get; init; }

    public DateTime? Deadline { get; init; }

    public AgentQuestion? Question { get; init; }

    /// <summary>The write that waits for the yes, with the fingerprint of its input: the yes is worth for this one only.</summary>
    public string? Tool { get; init; }

    public string? InputHash { get; init; }
}
