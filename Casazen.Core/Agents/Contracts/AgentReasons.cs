namespace Casazen.Core.Agents.Contracts;

/// <summary>The stable codes of the engine: they are stored, returned by the API and translated by it, never shown as they are.</summary>
public static class AgentReasons
{
    public const string Done = "step.done";
    public const string CheckPassed = "check.passed";
    public const string CheckFailed = "check.failed";
    public const string CheckPending = "check.pending";
    public const string CheckUnknown = "check.unknown";
    public const string ConditionNotMet = "step.condition_not_met";
    public const string ExecutorMissing = "step.kind_unavailable";
    public const string StepError = "step.error";
    public const string StepRejected = "step.rejected";
    public const string StepRetried = "step.retried";

    public const string ToolUnknown = "tool.unknown";
    public const string ToolNotAllowed = "tool.not_allowed";
    public const string ToolDisabled = "tool.disabled";
    public const string ToolForbidden = "tool.forbidden";
    public const string ToolOutOfScope = "tool.out_of_scope";
    public const string ToolInputInvalid = "tool.input_invalid";
    public const string ToolModuleMissing = "tool.module_missing";
    public const string ToolError = "tool.error";
    public const string ToolBusy = "tool.busy";
    public const string ToolUnavailable = "tool.unavailable";
    public const string ToolKeyReused = "tool.key_reused";
    public const string ToolNeedsConfirmation = "tool.needs_confirmation";
    public const string ToolAmountOverLimit = "amount.over_limit";
    public const string ToolSimulated = "tool.simulated";

    public const string ConfirmStep = "confirm.step";
    public const string ConfirmApproved = "confirm.approved";
    public const string ConfirmRejected = "confirm.rejected";
    public const string ConfirmExpired = "confirm.expired";
    public const string ConfirmSimulated = "confirm.simulated";

    public const string GoalReached = "goal.reached";
    public const string GoalPending = "goal.pending";
    public const string StepsDone = "goal.steps_done";

    public const string DeadlinePassed = "limit.deadline";
    public const string DeadlineAtRisk = "deadline.at_risk";
    public const string StepLimit = "limit.steps";
    public const string TokenLimit = "limit.tokens";
    public const string FlowDayLimit = "limit.flow_day";
    public const string DecisionLimit = "limit.decisions";
    public const string RevisionLimit = "limit.revisions";
    public const string NoProgress = "loop.no_progress";
    public const string SameAction = "loop.same_action";

    public const string AiOutOfCredit = "ai.out_of_credit";
    public const string AiUnavailable = "ai.unavailable";
    public const string AiAnswerInvalid = "ai.answer_invalid";
    public const string AiAsksPerson = "ai.asks_person";
    public const string AiDecided = "ai.decided";
    public const string AiRejected = "ai.rejected";
    public const string LimitedByPerson = "amount.set_by_person";

    public const string ModuleMissing = "run.module_missing";
    public const string OwnerMissing = "run.owner_missing";
    public const string OwnerNoAccess = "run.owner_no_access";
    public const string SubjectGone = "run.subject_gone";
    public const string FlowDeleted = "run.flow_deleted";
    public const string FlowPaused = "run.flow_paused";
    public const string FlowInvalid = "run.flow_invalid";
    public const string TakenOver = "run.taken_over";
    public const string CancelledByPerson = "run.cancelled";
    public const string Resumed = "run.resumed";
    public const string Started = "run.started";
    public const string EventArrived = "wait.event";
    public const string TimeArrived = "wait.time";
    public const string OwnerChanged = "flow.owner_changed";
}
