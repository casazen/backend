using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Models;

/// <summary>What one step remembers between two actions. It lives in the state of the run, so it survives a restart.</summary>
public sealed class AgentStepMemory
{
    /// <summary>When this visit of the step began. A restart or a wait does not move it, so whatever is worked out from it comes out the same.</summary>
    public DateTime? StartedAt { get; set; }

    public List<AgentTurn> Turns { get; set; } = [];

    // Decided and saved before it is carried out: after a restart the same action goes on, the model is not asked again.
    public AgentPendingAction? Pending { get; set; }

    public int InvalidAnswers { get; set; }

    /// <summary>How many times a webhook was sent with no answer: each one waits longer than the one before.</summary>
    public int Deliveries { get; set; }

    /// <summary>Why the work came back, or what the person answered: the next decision reads it once.</summary>
    public string? Note { get; set; }

    /// <summary>Where the note stands when the code read the case again after it: the AI has to know that what it sees is newer than what it was told.</summary>
    public AgentNotePlace? NotePlace { get; set; }

    /// <summary>What the person answered to the questions of this step. Every decision reads them: a question already answered is not asked again.</summary>
    public List<string> Answers { get; set; } = [];

    /// <summary>Fingerprints of the writes of the step, and of its reads since its last wait or write: the same one twice hands the case over.</summary>
    public HashSet<string> Writes { get; set; } = new(StringComparer.Ordinal);

    public HashSet<string> Reads { get; set; } = new(StringComparer.Ordinal);

    public AgentShieldState? Shield { get; set; }

    public AgentScriptMemory? Script { get; set; }

    /// <summary>The same words said twice are two notes: the second is not in the place of the first.</summary>
    public void Tell(string? note) => (Note, NotePlace) = (note, null);
}

/// <param name="Turns">How many turns there were when the note was written.</param>
public sealed record AgentNotePlace(string Note, int Turns);

/// <summary>
/// What a script started from and what it was told. After a yes or a restart it runs again from the top: it has to take the same way as before, or it would do again, with other values,
/// what it already did.
/// </summary>
public sealed class AgentScriptMemory
{
    public DateTime Now { get; set; }

    public DateTime Deadline { get; set; }

    public required AgentSubject Case { get; set; }

    /// <summary>The answers to its reads, by the key of the call.</summary>
    public Dictionary<string, AgentScriptRead> Reads { get; set; } = new(StringComparer.Ordinal);

    public long ReadBytes { get; set; }

    /// <summary>True from before the first action that may have left something behind.</summary>
    public bool Wrote { get; set; }
}

public sealed record AgentScriptRead(AgentStepOutcome Outcome, string ReasonCode, JsonElement? Output, IReadOnlyList<AgentEvidence>? Evidence);

/// <param name="ByCode">Read by the code before the AI was asked: the AI may not notice and read it once more.</param>
public sealed record AgentTurn(string CallId, string Tool, JsonElement Arguments, JsonElement Result, bool ByCode = false);

/// <param name="AskedAmount">The amount the person was asked about, when the action waits for a yes.</param>
/// <param name="ByCode">Chosen by the rules of the step, not by the AI.</param>
/// <param name="Closing">The words that end the step when this action succeeds: nobody asks the AI once more only to hear that it is over.</param>
public sealed record AgentPendingAction(string CallId, string Tool, JsonElement Arguments, decimal? AskedAmount = null, bool ByCode = false, string? Closing = null);

public enum AgentStepState
{
    Pending,
    Active,
    Done,
    Skipped,
    Failed,
}

public sealed class AgentStepProgressState
{
    public AgentStepState State { get; set; } = AgentStepState.Pending;

    public AgentStepOutcome? Outcome { get; set; }

    public int Revisions { get; set; }

    public int Retries { get; set; }

    // The two parts of the key of an action: how many times the step was reopened, and how many actions it did since. A wait or a restart changes neither.
    public int Visit { get; set; }

    public int Action { get; set; }

    public JsonElement? Output { get; set; }

    public AgentStepMemory Memory { get; set; } = new();
}

/// <summary>The state of a run between two steps, stored encrypted with it.</summary>
public sealed class AgentRunState
{
    public const string Empty = "{}";

    public Dictionary<string, AgentStepProgressState> Steps { get; set; } = new(StringComparer.Ordinal);

    // The last wait whose answer was already used: until the step that asked is saved, a restart finds the same answer again.
    public Guid? UsedWaitId { get; set; }

    /// <summary>The questions of the flow itself (<c>ask</c>) already put to the person: each one is asked once in a run.</summary>
    public HashSet<string> Asked { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The moment of the case the deadline was last taken from. A stay that changes moves both.</summary>
    public DateTime? DueBy { get; set; }

    // The run is stored as the case of its stay: which job of a supplier started it is known only here.
    public Guid? ServiceRequestId { get; set; }

    /// <summary>The case of a run as its steps were told it. Whoever looks at the run again, to judge it or to try another version on it, has to see the same one.</summary>
    /// <param name="known">The state of the run when it is already read: the whole of it is not read twice.</param>
    public static AgentSubject CaseOf(AgentRun run, AgentRunState? known = null)
    {
        ArgumentNullException.ThrowIfNull(run);

        var job = known is null ? AgentJson.Read<Opening>(run.StateJson)?.ServiceRequestId : known.ServiceRequestId;
        return new AgentSubject(run.SubjectType, run.SubjectId, run.PropertyId, run.BookingId) { ServiceRequestId = job };
    }

    private sealed class Opening
    {
        public Guid? ServiceRequestId { get; set; }
    }

    public int NextNumber { get; set; } = 1;

    // What was already used when a person gave the run back to the engine: the limits count from there, the totals do not start again.
    public int StepsBefore { get; set; }

    public int TokensBefore { get; set; }

    public int DecisionsBefore { get; set; }

    public AgentStepProgressState Of(string key)
    {
        if (!Steps.TryGetValue(key, out var step))
            Steps[key] = step = new AgentStepProgressState();
        return step;
    }

    public IReadOnlyDictionary<string, JsonElement> Outputs() =>
        Steps.Where(step => step.Value.Output is not null).ToDictionary(step => step.Key, step => step.Value.Output!.Value, StringComparer.Ordinal);
}
