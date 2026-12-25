using System.Diagnostics;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;

namespace Casazen.Infrastructure.Agents.Services.Observability;

/// <summary>
/// The spans of the engine. With nobody listening nothing is created, so an application that exports nowhere pays nothing. They carry identifiers, technical names, codes and numbers:
/// what a person wrote, or the AI answered, never gets here.
/// </summary>
public static class AgentTelemetry
{
    public const string SourceName = "Casazen.Agents.Engine";

    /// <summary>The spans and the measures of the framework that asks the AI.</summary>
    public const string FrameworkSourceName = "Casazen.Agents";

    public const string Prefix = "agent.";
    public const string Run = "agent.run";
    public const string Turn = "agent.turn";
    public const string Step = "agent.step";
    public const string Tool = "agent.tool";
    public const string Script = "agent.script";
    public const string Webhook = "agent.webhook";
    public const string Check = "agent.check";
    public const string Confirmation = "agent.confirmation";

    /// <summary>The name of whatever is not in the catalog: an AI can write anything where a name goes.</summary>
    public const string Unknown = "unknown";

    private const string Ended = "-00";
    private const string GoesOn = "-01";

    private static readonly ActivitySource Source = new(SourceName);
    private static readonly AsyncLocal<string?> Rehearsed = new();

    /// <summary>The runs of invented businesses are traced with the name of their case and are not counted: they would tell a wrong story of how the agents of the customers are doing.</summary>
    public static bool IsRehearsal => Rehearsed.Value is not null;

    public static IDisposable Rehearse(string name)
    {
        Rehearsed.Value = name;
        return new Curtain();
    }

    /// <summary>
    /// One trace for every stretch of work of a run, from when it starts or is woken to when it waits or ends. The steps of a stretch are jobs of their own, maybe in other processes, so
    /// they meet through what is written on the run. A stretch that follows a wait, even of days, is another trace with a link to the one before.
    /// </summary>
    public static Activity? StartRun(AgentRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (!Source.HasListeners())
            return null;

        var known = ActivityContext.TryParse(run.TraceParent, null, isRemote: true, out var stretch);
        var goesOn = known && run.TraceParent!.EndsWith(GoesOn, StringComparison.Ordinal);

        // Who asked for the run, or the job that ran before in the same thread, is not what the run belongs to.
        Activity.Current = null;
        var activity = goesOn
            ? Source.StartActivity(Turn, ActivityKind.Internal, stretch)
            : Source.StartActivity(Run, ActivityKind.Internal, default(ActivityContext), links: known ? [new ActivityLink(stretch)] : null);
        if (activity is null)
            return null;

        activity.SetTag(AgentTelemetryNames.Org, run.OrgId);
        activity.SetTag(AgentTelemetryNames.Run, run.Id);
        activity.SetTag(AgentTelemetryNames.Flow, run.FlowId);
        activity.SetTag(AgentTelemetryNames.FlowVersion, run.FlowVersionNumber);
        activity.SetTag(AgentTelemetryNames.Specialist, run.Specialist);
        activity.SetTag(AgentTelemetryNames.Trigger, CodeOf(run.TriggerKind));
        activity.SetTag(AgentTelemetryNames.DryRun, run.DryRun);
        activity.SetTag(AgentTelemetryNames.Evaluation, Rehearsed.Value);
        if (!goesOn)
            run.TraceParent = $"00-{activity.TraceId.ToHexString()}-{activity.SpanId.ToHexString()}{GoesOn}";
        return activity;
    }

    /// <summary>The run waits or is over: what comes next is another trace.</summary>
    public static void EndStretch(AgentRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.TraceParent is { Length: AgentRun.TraceParentLength } parent)
            run.TraceParent = parent[..^Ended.Length] + Ended;
        if (Mine is { } activity)
            activity.SetTag(AgentTelemetryNames.Status, CodeOf(run.Status)).SetTag(AgentTelemetryNames.Reason, run.StatusCode);
    }

    private static Activity? Mine => Activity.Current is { Source.Name: SourceName } activity ? activity : null;

    public static string? TraceIdOf(string? traceParent) =>
        ActivityContext.TryParse(traceParent, null, out var context) ? context.TraceId.ToHexString() : null;

    public static string? CurrentTraceId() => Mine?.TraceId.ToHexString();

    public static Activity? Start(string name) => Source.StartActivity(name);

    public static Activity? StartStep(AgentStepContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Source.StartActivity(Step)?
            .SetTag(AgentTelemetryNames.Org, context.OrgId)
            .SetTag(AgentTelemetryNames.Run, context.RunId)
            .SetTag(AgentTelemetryNames.Flow, context.FlowId)
            .SetTag(AgentTelemetryNames.StepNumber, context.Number)
            .SetTag(AgentTelemetryNames.StepKind, CodeOf(context.Step.Kind))
            .SetTag(AgentTelemetryNames.DryRun, context.DryRun);
    }

    public static void End(Activity? activity, AgentStepOutcome outcome, string? reasonCode)
    {
        if (activity is null)
            return;

        activity.SetTag(AgentTelemetryNames.Outcome, CodeOf(outcome));
        activity.SetTag(AgentTelemetryNames.Reason, reasonCode);
        if (outcome == AgentStepOutcome.Failed)
            activity.SetStatus(ActivityStatusCode.Error);
    }

    public static string CodeOf<TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        var name = value.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private sealed class Curtain : IDisposable
    {
        public void Dispose() => Rehearsed.Value = null;
    }
}
