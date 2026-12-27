using System.Diagnostics.Metrics;
using Casazen.Infrastructure.Agents.Services.Observability;
using OpenTelemetry.Metrics;

namespace Casazen.Web.Platform.Telemetry;

/// <summary>
/// What is measured, with which labels and with how many combinations at most. A measure that is not here is not sent. The free plan of the destination keeps 10,000 series for everything, so
/// the ceiling of all of them together is known before the first number leaves.
/// </summary>
public static class TelemetryMetricViews
{
    private static readonly double[] Seconds = [0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120];
    private static readonly double[] ToolSeconds = [0.05, 0.25, 1, 5, 30];
    private static readonly double[] PortalSeconds = [1, 5, 15, 45, 120];
    private static readonly double[] RunSeconds = [30, 120, 600, 3_600, 21_600, 86_400, 604_800];
    private static readonly double[] TokenSizes = [256, 1_024, 4_096, 16_384, 65_536];

    private static readonly Dictionary<string, View> Views = new(StringComparer.Ordinal)
    {
        [AgentMetrics.Runs] = new(60, null, AgentTelemetryNames.Specialist, AgentTelemetryNames.Result),
        [AgentMetrics.RunEndings] = new(100, null, AgentTelemetryNames.Reason),
        [AgentMetrics.RunDuration] = new(16, RunSeconds, AgentTelemetryNames.Specialist),
        [AgentMetrics.Steps] = new(80, null, AgentTelemetryNames.StepKind, AgentTelemetryNames.Outcome),
        [AgentMetrics.StepDuration] = new(12, Seconds, AgentTelemetryNames.StepKind),
        [AgentMetrics.ToolCalls] = new(400, null, AgentTelemetryNames.Tool, AgentTelemetryNames.Outcome),
        [AgentMetrics.ToolDuration] = new(130, ToolSeconds, AgentTelemetryNames.Tool),
        [AgentMetrics.ModelCalls] = new(60, null, AgentTelemetryNames.Provider, AgentTelemetryNames.Model, AgentTelemetryNames.Outcome),
        [AgentMetrics.ModelDuration] = new(10, Seconds, AgentTelemetryNames.Provider, AgentTelemetryNames.Model),
        [AgentMetrics.Tokens] = new(10, null, AgentTelemetryNames.Provider, AgentTelemetryNames.Model),
        [AgentMetrics.ProviderErrors] = new(30, null, AgentTelemetryNames.Provider, AgentTelemetryNames.Reason),
        [AgentMetrics.PortalWork] = new(200, null, AgentTelemetryNames.Portal, AgentTelemetryNames.PortalPart, AgentTelemetryNames.Outcome, AgentTelemetryNames.Reason),
        [AgentMetrics.PortalDuration] = new(40, PortalSeconds, AgentTelemetryNames.Portal, AgentTelemetryNames.PortalPart),
        [AgentMetrics.Blocked] = new(40, null, AgentTelemetryNames.Reason),
        [AgentMetrics.OutOfLimits] = new(10, null, AgentTelemetryNames.Reason),
        [AgentMetrics.Alerts] = new(10, null, AgentTelemetryNames.Alert),
        [AgentMetrics.BuilderKnowledge] = new(70, null, AgentTelemetryNames.Knowledge, AgentTelemetryNames.Outcome),
        [AgentMetrics.BuilderPlans] = new(45, null, AgentTelemetryNames.Reason, AgentTelemetryNames.Outcome),
        [AgentMetrics.BuilderEstimates] = new(3, TokenSizes, AgentTelemetryNames.Outcome),
        [AgentMetrics.BuilderRequests] = new(5, null, AgentTelemetryNames.Outcome),
        [AgentMetrics.BuilderQuestions] = new(8, null, AgentTelemetryNames.Stage),
        [AgentMetrics.StuckRuns] = new(1, null),
        ["gen_ai.client.operation.duration"] = new(20, Seconds, TelemetryAttributes.GenAiOperation, TelemetryAttributes.GenAiModel, AgentTelemetryNames.ErrorType),
        ["gen_ai.client.token.usage"] = new(20, TokenSizes, "gen_ai.token.type", TelemetryAttributes.GenAiModel),
    };

    /// <summary>All the combinations of all the measures at their ceiling, for one instance of the application.</summary>
    public static int MaxSeries => Views.Values.Sum(view => (view.Combinations + 1) * (view.Bounds is { } bounds ? bounds.Length + 3 : 1));

    public static IReadOnlyCollection<string> Labels => Views.Values.SelectMany(view => view.Labels).ToHashSet(StringComparer.Ordinal);

    public static MetricStreamConfiguration Of(Instrument instrument)
    {
        ArgumentNullException.ThrowIfNull(instrument);
        if (!Views.TryGetValue(instrument.Name, out var view))
            return MetricStreamConfiguration.Drop;

        return view.Bounds is { } bounds
            ? new ExplicitBucketHistogramConfiguration { Boundaries = bounds, RecordMinMax = false, TagKeys = view.Labels, CardinalityLimit = view.Combinations }
            : new MetricStreamConfiguration { TagKeys = view.Labels, CardinalityLimit = view.Combinations };
    }

    private sealed record View(int Combinations, double[]? Bounds, params string[] Labels);
}
