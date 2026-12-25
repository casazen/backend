using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;

namespace Casazen.Core.Agents;

public enum AgentRunResult
{
    Alone,
    WithPerson,
    Failed,
    Cancelled,
}

/// <summary>How a run that is over is counted, for the staff page and for the measures alike.</summary>
public static class AgentRunResults
{
    /// <summary>A run left to a person for one of these did not work. For any other code the flow did what it had to: it called the person.</summary>
    public static IReadOnlyList<string> TechnicalCodes { get; } =
    [
        AgentReasons.ExecutorMissing, AgentReasons.StepError, AgentReasons.CheckUnknown,
        AgentReasons.ToolUnknown, AgentReasons.ToolNotAllowed, AgentReasons.ToolOutOfScope, AgentReasons.ToolInputInvalid, AgentReasons.ToolKeyReused,
        AgentReasons.ToolError, AgentReasons.ToolBusy, AgentReasons.ToolUnavailable,
        AgentReasons.AiUnavailable, AgentReasons.AiAnswerInvalid,
        AgentReasons.StepLimit, AgentReasons.TokenLimit, AgentReasons.FlowDayLimit, AgentReasons.DecisionLimit, AgentReasons.NoProgress, AgentReasons.SameAction,
        AgentReasons.FlowInvalid,
        AgentScriptReasons.Timeout, AgentScriptReasons.Memory, AgentScriptReasons.TooManyStatements, AgentScriptReasons.Recursion, AgentScriptReasons.Syntax, AgentScriptReasons.Error,
        AgentScriptReasons.OutputInvalid, AgentScriptReasons.OutputTooLarge, AgentScriptReasons.CallInputInvalid, AgentScriptReasons.FunctionNotDeclared, AgentScriptReasons.ToolRejected,
        AgentScriptReasons.ToolFailed, AgentScriptReasons.AnalysisFailed, AgentScriptReasons.CodeTooLarge, AgentScriptReasons.InputTooLarge, AgentScriptReasons.FunctionsInvalid,
        AgentScriptReasons.TooManyCalls, AgentScriptReasons.ToolTimeout, AgentScriptReasons.ToolResultTooLarge, AgentScriptReasons.Busy, AgentScriptReasons.IsolationUnavailable,
        AgentScriptReasons.ProtocolViolation, AgentScriptReasons.Terminated, AgentScriptReasons.Missing, AgentScriptReasons.Altered,
        AgentWebhookReasons.TargetMissing, AgentWebhookReasons.AddressBlocked, AgentWebhookReasons.Redirected, AgentWebhookReasons.Refused, AgentWebhookReasons.Unreachable,
        AgentWebhookReasons.TooLarge,
        PortalReasons.SiteRefused, PortalReasons.SiteDown, PortalReasons.PageChanged, PortalReasons.AddressNotApproved, PortalReasons.SubmitUncertain,
        PortalReasons.BrowserUnavailable, PortalReasons.BrowserBusy, PortalReasons.BrowserFailed, PortalReasons.PortalUnknown, PortalReasons.OperationUnknown, PortalReasons.SecretsUnavailable,
        AgentRoutineReasons.Stuck, AgentRoutineReasons.Missing, AgentRoutineReasons.BuiltinFailed,
    ];

    private static readonly HashSet<string> Technical = new(TechnicalCodes, StringComparer.Ordinal);

    /// <summary>What the guard of the tools said no to: somebody asked for more than the step may do.</summary>
    public static IReadOnlyList<string> BlockedCodes { get; } =
    [
        AgentReasons.ToolNotAllowed, AgentReasons.ToolForbidden, AgentReasons.ToolOutOfScope, AgentReasons.ToolModuleMissing, AgentReasons.ToolDisabled, AgentReasons.ToolKeyReused,
    ];

    public static IReadOnlyList<string> InvalidAnswerCodes { get; } =
        [AgentModelReasons.InvalidAnswer, AgentModelReasons.InvalidArguments, AgentModelReasons.MalformedResponse, AgentModelReasons.EmptyAnswer];

    /// <summary>The provider did not do its part. A credit that is over or an answer that cannot be used say nothing of whether it is up.</summary>
    public static IReadOnlyList<string> ProviderErrorCodes { get; } =
        [AgentModelReasons.ProviderError, AgentModelReasons.ProviderTimeout, AgentModelReasons.MalformedResponse, AgentModelReasons.PlatformBudget];

    public static AgentRunResult Of(AgentRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return run switch
        {
            { Status: AgentRunStatus.Cancelled } => AgentRunResult.Cancelled,
            { Status: AgentRunStatus.Failed } => AgentRunResult.Failed,
            { Status: AgentRunStatus.HandedOver, StatusCode: { } code } when Technical.Contains(code) => AgentRunResult.Failed,
            { Status: AgentRunStatus.Done, WithPerson: false } => AgentRunResult.Alone,
            _ => AgentRunResult.WithPerson,
        };
    }
}
