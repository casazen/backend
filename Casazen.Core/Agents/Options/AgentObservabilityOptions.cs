namespace Casazen.Core.Agents.Options;

public sealed class AgentObservabilityOptions
{
    public const string SectionName = "AgentObservability";

    public const string TraceIdPlaceholder = "{traceId}";

    /// <summary>The address of a trace in the tool of the staff, with <c>{traceId}</c> in it. Empty: the staff page shows no link.</summary>
    public string TraceUrlTemplate { get; set; } = string.Empty;

    /// <summary>The part of the ordinary HTTP traffic that is traced. The runs of the agents always are.</summary>
    public double HttpSampleRatio { get; set; } = 0.05;

    public int CallRetentionDays { get; set; } = 90;

    /// <summary>How late a run has to be on its own next step before it counts as stuck.</summary>
    public int StuckMinutes { get; set; } = 30;

    public AgentAlertOptions Alerts { get; set; } = new();

    public string? UrlOf(string? traceId) =>
        string.IsNullOrEmpty(traceId) || !TraceUrlTemplate.Contains(TraceIdPlaceholder, StringComparison.Ordinal)
            ? null
            : TraceUrlTemplate.Replace(TraceIdPlaceholder, traceId, StringComparison.Ordinal);
}

/// <summary>When a problem deserves an alert. One that needs a ratio also needs a minimum of cases: one failure out of one says nothing.</summary>
public sealed class AgentAlertOptions
{
    public int ProviderWindowMinutes { get; set; } = 15;

    public int ProviderMinCalls { get; set; } = 3;

    public double ProviderErrorRatio { get; set; } = 0.5;

    public int FailureWindowMinutes { get; set; } = 60;

    public int FailureMinRuns { get; set; } = 5;

    public double FailureRatio { get; set; } = 0.3;

    public int StuckRuns { get; set; } = 1;

    /// <summary>How many times the usual day the last 24 hours have to cost.</summary>
    public double TokenFactor { get; set; } = 3;

    public long TokenMinimum { get; set; } = 200_000;

    /// <summary>An absolute limit for 24 hours. Zero: only the comparison with the usual day.</summary>
    public long TokensPerDay { get; set; }

    public int OutOfLimitsHours { get; set; } = 24;

    public int CloseAfterMinutes { get; set; } = 10;
}
