using System.Diagnostics;
using System.Diagnostics.Metrics;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;

namespace Casazen.Infrastructure.Agents.Services.Observability;

/// <summary>
/// The measures of the engine. A label has few values, all known in advance: never an organization, a run, a flow, a house or a person, because each value is one more series to keep.
/// </summary>
public static class AgentMetrics
{
    public const string Runs = "casazen.agents.runs";
    public const string RunEndings = "casazen.agents.run.endings";
    public const string RunDuration = "casazen.agents.run.duration";
    public const string Steps = "casazen.agents.steps";
    public const string StepDuration = "casazen.agents.step.duration";
    public const string ToolCalls = "casazen.agents.tool.calls";
    public const string ToolDuration = "casazen.agents.tool.duration";
    public const string ModelCalls = "casazen.agents.model.calls";
    public const string ModelDuration = "casazen.agents.model.duration";
    public const string Tokens = "casazen.agents.tokens";
    public const string ProviderErrors = "casazen.agents.provider.errors";
    public const string PortalWork = "casazen.agents.portal.work";
    public const string PortalDuration = "casazen.agents.portal.duration";
    public const string Blocked = "casazen.agents.blocked";
    public const string OutOfLimits = "casazen.agents.out_of_limits";
    public const string Alerts = "casazen.agents.alerts";
    public const string BuilderKnowledge = "casazen.agents.builder.knowledge";
    public const string BuilderPlans = "casazen.agents.builder.plans";
    public const string BuilderEstimates = "casazen.agents.builder.estimate";
    public const string BuilderRequests = "casazen.agents.builder.requests";
    public const string BuilderQuestions = "casazen.agents.builder.questions";
    public const string StuckRuns = "casazen.agents.runs.stuck";

    // The job that counts runs on one instance at a time: a count nobody renews stops being exported, or two instances would tell two stories.
    private static readonly TimeSpan StuckValidity = TimeSpan.FromMinutes(15);

    private static readonly Meter Meter = new(AgentTelemetry.SourceName);
    private static readonly Counter<long> RunCount = Meter.CreateCounter<long>(Runs, "{run}");
    private static readonly Counter<long> EndingCount = Meter.CreateCounter<long>(RunEndings, "{run}");
    private static readonly Histogram<double> RunTime = Meter.CreateHistogram<double>(RunDuration, "s");
    private static readonly Counter<long> StepCount = Meter.CreateCounter<long>(Steps, "{step}");
    private static readonly Histogram<double> StepTime = Meter.CreateHistogram<double>(StepDuration, "s");
    private static readonly Counter<long> ToolCount = Meter.CreateCounter<long>(ToolCalls, "{call}");
    private static readonly Histogram<double> ToolTime = Meter.CreateHistogram<double>(ToolDuration, "s");
    private static readonly Counter<long> ModelCount = Meter.CreateCounter<long>(ModelCalls, "{call}");
    private static readonly Histogram<double> ModelTime = Meter.CreateHistogram<double>(ModelDuration, "s");
    private static readonly Counter<long> TokenCount = Meter.CreateCounter<long>(Tokens, "{token}");
    private static readonly Counter<long> ProviderErrorCount = Meter.CreateCounter<long>(ProviderErrors, "{error}");
    private static readonly Counter<long> PortalCount = Meter.CreateCounter<long>(PortalWork, "{part}");
    private static readonly Histogram<double> PortalTime = Meter.CreateHistogram<double>(PortalDuration, "s");
    private static readonly Counter<long> BlockedCount = Meter.CreateCounter<long>(Blocked, "{call}");
    private static readonly Counter<long> OutOfLimitsCount = Meter.CreateCounter<long>(OutOfLimits, "{action}");
    private static readonly Counter<long> AlertCount = Meter.CreateCounter<long>(Alerts, "{alert}");

    private static readonly Counter<long> KnowledgeCount = Meter.CreateCounter<long>(BuilderKnowledge, "{draft}");
    private static readonly Counter<long> PlanCount = Meter.CreateCounter<long>(BuilderPlans, "{plan}");
    private static readonly Histogram<long> EstimateSize = Meter.CreateHistogram<long>(BuilderEstimates, "{token}");

    private static readonly Counter<long> RequestCount = Meter.CreateCounter<long>(BuilderRequests, "{request}");

    private static readonly Counter<long> QuestionCount = Meter.CreateCounter<long>(BuilderQuestions, "{question}");

    private static readonly HashSet<string> BlockedCodes = new(AgentRunResults.BlockedCodes, StringComparer.Ordinal);
    private static readonly HashSet<string> ProviderErrorCodes = new(AgentRunResults.ProviderErrorCodes, StringComparer.Ordinal);

    private static StuckCount? _stuck;

    static AgentMetrics() => Meter.CreateObservableGauge(StuckRuns, ReadStuck, "{run}");

    public static void RunEnded(AgentRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (AgentTelemetry.IsRehearsal)
            return;

        var specialist = new KeyValuePair<string, object?>(AgentTelemetryNames.Specialist, run.Specialist ?? AgentTelemetry.Unknown);
        var result = new KeyValuePair<string, object?>(AgentTelemetryNames.Result, AgentTelemetry.CodeOf(AgentRunResults.Of(run)));
        RunCount.Add(1, specialist, result);
        EndingCount.Add(1, new KeyValuePair<string, object?>(AgentTelemetryNames.Reason, run.StatusCode));
        if (run.EndedAt is { } ended)
            RunTime.Record((ended - run.StartedAt).TotalSeconds, specialist);
    }

    public static void StepEnded(AgentStepKind kind, AgentStepOutcome outcome, TimeSpan duration)
    {
        if (AgentTelemetry.IsRehearsal)
            return;

        var label = new KeyValuePair<string, object?>(AgentTelemetryNames.StepKind, AgentTelemetry.CodeOf(kind));
        StepCount.Add(1, label, new KeyValuePair<string, object?>(AgentTelemetryNames.Outcome, AgentTelemetry.CodeOf(outcome)));
        StepTime.Record(duration.TotalSeconds, label);
    }

    public static void Called(AgentCallRecord call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (AgentTelemetry.IsRehearsal)
            return;

        if (call.Kind == AgentCallKind.Model)
        {
            ModelCalled(call);
            return;
        }

        var tool = new KeyValuePair<string, object?>(AgentTelemetryNames.Tool, call.Tool ?? AgentTelemetry.CodeOf(call.Kind));
        ToolCount.Add(1, tool, new KeyValuePair<string, object?>(AgentTelemetryNames.Outcome, AgentTelemetry.CodeOf(call.Outcome)));
        ToolTime.Record(call.Duration.TotalSeconds, tool);
        if (call.ReasonCode is { } code && BlockedCodes.Contains(code))
            BlockedCount.Add(1, new KeyValuePair<string, object?>(AgentTelemetryNames.Reason, code));
    }

    private static void ModelCalled(AgentCallRecord call)
    {
        var labels = new TagList
        {
            { AgentTelemetryNames.Provider, call.Provider },
            { AgentTelemetryNames.Model, call.Model },
        };
        ModelTime.Record(call.Duration.TotalSeconds, labels);
        TokenCount.Add(call.Tokens, labels);
        labels.Add(AgentTelemetryNames.Outcome, call.ReasonCode ?? AgentTelemetry.CodeOf(call.Outcome));
        ModelCount.Add(1, labels);
        if (call.ReasonCode is { } code && ProviderErrorCodes.Contains(code))
            ProviderErrorCount.Add(1, new KeyValuePair<string, object?>(AgentTelemetryNames.Provider, call.Provider), new KeyValuePair<string, object?>(AgentTelemetryNames.Reason, code));
    }

    public static void PortalWorked(string part, string? portal, PortalAccessOutcome outcome, string reasonCode, TimeSpan duration)
    {
        if (AgentTelemetry.IsRehearsal)
            return;

        var site = new KeyValuePair<string, object?>(AgentTelemetryNames.Portal, portal ?? AgentTelemetry.Unknown);
        var what = new KeyValuePair<string, object?>(AgentTelemetryNames.PortalPart, part);
        PortalCount.Add(
            1, site, what, new KeyValuePair<string, object?>(AgentTelemetryNames.Outcome, AgentTelemetry.CodeOf(outcome)), new KeyValuePair<string, object?>(AgentTelemetryNames.Reason, reasonCode));
        PortalTime.Record(duration.TotalSeconds, site, what);
    }

    public static void WentOutOfLimits(string code)
    {
        if (!AgentTelemetry.IsRehearsal)
            OutOfLimitsCount.Add(1, new KeyValuePair<string, object?>(AgentTelemetryNames.Reason, code));
    }

    /// <param name="knowledge">The key of a ready flow or of a recipe, or whether it was what the organization accepted before: never whose.</param>
    public static void KnowledgeUsed(string knowledge, string use)
    {
        if (!AgentTelemetry.IsRehearsal)
            KnowledgeCount.Add(1, new KeyValuePair<string, object?>(AgentTelemetryNames.Knowledge, knowledge), new KeyValuePair<string, object?>(AgentTelemetryNames.Outcome, use));
    }

    /// <param name="code">The rule on the way of working or on the trade that a plan met.</param>
    public static void PlanLookedAt(string code, string what)
    {
        if (!AgentTelemetry.IsRehearsal)
            PlanCount.Add(1, new KeyValuePair<string, object?>(AgentTelemetryNames.Reason, code), new KeyValuePair<string, object?>(AgentTelemetryNames.Outcome, what));
    }

    public static void PlanEstimated(long tokensPerCase, string basis)
    {
        if (!AgentTelemetry.IsRehearsal)
            EstimateSize.Record(tokensPerCase, new KeyValuePair<string, object?>(AgentTelemetryNames.Outcome, basis));
    }

    /// <summary>How a request for a flow ended: <see cref="BuilderOutcomes.FirstTry"/> over all of them is how often the first draft was right.</summary>
    public static void RequestEnded(string outcome)
    {
        if (!AgentTelemetry.IsRehearsal)
            RequestCount.Add(1, new KeyValuePair<string, object?>(AgentTelemetryNames.Outcome, outcome));
    }

    /// <param name="stage">Where the question was born: one of a few places of the Builder, never what it asks.</param>
    public static void QuestionAsked(string stage)
    {
        if (!AgentTelemetry.IsRehearsal)
            QuestionCount.Add(1, new KeyValuePair<string, object?>(AgentTelemetryNames.Stage, stage));
    }

    public static void AlertOpened(AgentAlertKind kind) => AlertCount.Add(1, new KeyValuePair<string, object?>(AgentTelemetryNames.Alert, AgentTelemetry.CodeOf(kind)));

    public static void Stuck(int runs)
    {
        _stuck = new StuckCount(runs, Stopwatch.GetTimestamp());

        // A counter born with its first event has nothing before it to be compared with: that event, the one that matters, would not be seen as a growth.
        foreach (var code in AgentViolations.All)
            OutOfLimitsCount.Add(0, new KeyValuePair<string, object?>(AgentTelemetryNames.Reason, code));
        foreach (var kind in Enum.GetValues<AgentAlertKind>())
            AlertCount.Add(0, new KeyValuePair<string, object?>(AgentTelemetryNames.Alert, AgentTelemetry.CodeOf(kind)));
    }

    private static IEnumerable<Measurement<long>> ReadStuck() =>
        _stuck is { } known && Stopwatch.GetElapsedTime(known.At) <= StuckValidity ? [new Measurement<long>(known.Runs)] : [];

    private sealed record StuckCount(int Runs, long At);
}
