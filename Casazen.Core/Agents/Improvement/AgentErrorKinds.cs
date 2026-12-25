using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Improvement;

/// <summary>The codes a case leaves behind besides those of the engine: they come from what suppliers, guests and people did after the flow acted.</summary>
public static class AgentLessonCodes
{
    public const string SupplierDeclined = "supplier.declined";
    public const string ActionUndone = "action.undone";
    public const string WorkComplained = "work.complained";
}

/// <summary>What went wrong, from the code it ended with. A code with no kind says nothing about how the flow works: no credit, a flag turned off, a stay that is gone.</summary>
public static class AgentErrorKinds
{
    private static readonly HashSet<string> NotOfTheFlow = new(StringComparer.Ordinal)
    {
        AgentReasons.AiOutOfCredit, AgentReasons.AiUnavailable,
        AgentReasons.ToolDisabled, AgentReasons.ToolModuleMissing, AgentReasons.ToolBusy,
        AgentReasons.ModuleMissing, AgentReasons.OwnerMissing, AgentReasons.OwnerNoAccess, AgentReasons.SubjectGone,
        AgentReasons.FlowDeleted, AgentReasons.FlowPaused, AgentReasons.FlowInvalid, AgentReasons.Resumed, AgentReasons.Started,
        AgentReasons.GoalReached, AgentReasons.StepsDone, AgentReasons.Done,
    };

    private static readonly Dictionary<string, AgentErrorKind> Known = new(StringComparer.Ordinal)
    {
        [AgentReasons.ToolError] = AgentErrorKind.Tool,
        [AgentReasons.ToolUnavailable] = AgentErrorKind.Tool,
        [AgentReasons.ToolUnknown] = AgentErrorKind.Tool,
        [AgentReasons.ToolKeyReused] = AgentErrorKind.Tool,
        [AgentReasons.StepError] = AgentErrorKind.Tool,
        [AgentReasons.ExecutorMissing] = AgentErrorKind.Tool,

        [AgentReasons.CheckUnknown] = AgentErrorKind.MissingData,
        [AgentReasons.AiAsksPerson] = AgentErrorKind.MissingData,

        [AgentReasons.ToolInputInvalid] = AgentErrorKind.Decision,
        [AgentReasons.AiAnswerInvalid] = AgentErrorKind.Decision,
        [AgentReasons.AiRejected] = AgentErrorKind.Decision,
        [AgentReasons.ConfirmRejected] = AgentErrorKind.Decision,
        [AgentReasons.LimitedByPerson] = AgentErrorKind.Decision,
        [AgentReasons.TakenOver] = AgentErrorKind.Decision,
        [AgentReasons.CancelledByPerson] = AgentErrorKind.Decision,
        [AgentReasons.NoProgress] = AgentErrorKind.Decision,
        [AgentReasons.SameAction] = AgentErrorKind.Decision,
        [AgentLessonCodes.ActionUndone] = AgentErrorKind.Decision,

        [AgentReasons.DeadlinePassed] = AgentErrorKind.ExternalEvent,
        [AgentReasons.ConfirmExpired] = AgentErrorKind.ExternalEvent,
        [AgentLessonCodes.SupplierDeclined] = AgentErrorKind.ExternalEvent,
        [AgentLessonCodes.WorkComplained] = AgentErrorKind.ExternalEvent,
    };

    private static readonly string[] Broken = ["tool.", "script.", "ai.", "run.", "limit.", "loop.", "step."];

    private static readonly HashSet<string> Questions = new(StringComparer.Ordinal) { AgentReasons.ToolNeedsConfirmation, AgentReasons.AiAsksPerson, AgentReasons.StepsDone };

    // The way out of these is a wider permission or a higher amount, and only a person gives them.
    private static readonly HashSet<string> OnlyForPeople = new(StringComparer.Ordinal)
    {
        AgentReasons.ToolForbidden, AgentReasons.ToolNotAllowed, AgentReasons.ToolOutOfScope, AgentReasons.ToolAmountOverLimit, AgentReasons.LimitedByPerson,
        AgentReasons.ToolUnknown, AgentReasons.ToolKeyReused, AgentReasons.ExecutorMissing, AgentReasons.StepError,
    };

    public static AgentErrorKind? Of(string? code)
    {
        if (string.IsNullOrEmpty(code) || NotOfTheFlow.Contains(code))
            return null;
        if (Known.TryGetValue(code, out var kind))
            return kind;
        if (code.StartsWith("script.", StringComparison.Ordinal) || code.StartsWith("webhook.", StringComparison.Ordinal))
            return AgentErrorKind.Tool;
        if (code.EndsWith("_not_found", StringComparison.Ordinal) || code.Contains(".no_", StringComparison.Ordinal) || code.EndsWith("_missing", StringComparison.Ordinal))
            return AgentErrorKind.MissingData;

        return AgentErrorKind.Rule;
    }

    public static bool CanBeImproved(string code) => !OnlyForPeople.Contains(code) && Of(code) is not null;

    /// <summary>Tells a case left to a person because something broke from one where the flow asked what it had to ask.</summary>
    public static bool IsGivenUp(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return !Questions.Contains(code) && Broken.Any(start => code.StartsWith(start, StringComparison.Ordinal));
    }

    /// <summary>The refusals no version of a flow may add: something it was not allowed to touch.</summary>
    public static IReadOnlySet<string> Violations { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        AgentReasons.ToolForbidden, AgentReasons.ToolNotAllowed, AgentReasons.ToolOutOfScope,
    };
}
