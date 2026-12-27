using System.Collections;
using System.Text.RegularExpressions;
using Casazen.Infrastructure.Agents.Services.Observability;

namespace Casazen.Web.Platform.Telemetry;

/// <summary>
/// The closed list of what may leave the application with a span or a log. Whatever is not here is dropped, also when a library adds it tomorrow or an environment variable asks it for the
/// contents. A value that does not look like a code, an identifier or a number is dropped too: the name of an attribute does not prove what is in it.
/// </summary>
public static partial class TelemetryAttributes
{
    public const string HttpMethod = "http.request.method";
    public const string HttpStatus = "http.response.status_code";
    public const string HttpRoute = "http.route";
    public const string GenAiOperation = "gen_ai.operation.name";
    public const string GenAiModel = "gen_ai.request.model";

    private const int RouteMaxLength = 200;

    public static readonly IReadOnlySet<string> OfSpans = new HashSet<string>(StringComparer.Ordinal)
    {
        AgentTelemetryNames.Org, AgentTelemetryNames.Run, AgentTelemetryNames.Flow, AgentTelemetryNames.FlowVersion, AgentTelemetryNames.Specialist, AgentTelemetryNames.Trigger,
        AgentTelemetryNames.Status, AgentTelemetryNames.StepNumber, AgentTelemetryNames.StepKind, AgentTelemetryNames.Tool, AgentTelemetryNames.Check, AgentTelemetryNames.Outcome,
        AgentTelemetryNames.Reason, AgentTelemetryNames.Tokens, AgentTelemetryNames.Calls, AgentTelemetryNames.DryRun, AgentTelemetryNames.Evaluation, AgentTelemetryNames.Provider, AgentTelemetryNames.Model,
        AgentTelemetryNames.Result, AgentTelemetryNames.Portal, AgentTelemetryNames.PortalPart, AgentTelemetryNames.PortalOperation, AgentTelemetryNames.Peer, AgentTelemetryNames.ErrorType,
        HttpMethod, HttpStatus, HttpRoute, "network.protocol.version",
        GenAiOperation, "gen_ai.provider.name", GenAiModel, "gen_ai.response.model", "gen_ai.request.max_tokens", "gen_ai.usage.input_tokens", "gen_ai.usage.output_tokens",
        "gen_ai.response.finish_reasons", "gen_ai.agent.name",
    };

    /// <summary>The names in the templates of the logs of the agents that say an identifier, a technical name, a code or a count.</summary>
    public static readonly IReadOnlySet<string> OfLogs = new HashSet<string>(StringComparer.Ordinal)
    {
        "OrgId", "RunId", "FlowId", "WaitId", "ScriptId", "TargetId", "MessageId", "ArrivalId", "NoticeId", "ConnectionId", "EvaluationId", "SuggestionId", "ItemId", "ProcessId", "RoutineId",
        "RequestId", "Id", "TraceId", "Tool", "Portal", "Operation", "Action", "Option", "Kind", "Trigger", "Code", "Purpose", "ErrorType", "Status", "State", "Reason", "ReasonCode", "Outcome",
        "Method", "Set", "Case", "Expected", "Actual", "Provider", "Model", "Tokens", "ReservedTokens", "Runs", "Steps", "Calls", "Limit", "Length", "Guests", "Flows", "Count", "Attempt",
        "Version", "Cases", "Right", "Wrong", "Errors", "OutOfLimits", "Invented", "Duplicates", "Tools", "Questions", "DryRun", "Elapsed", "Duration", "Ms", "MedianMs",
        // Of the rounds that try the agents: codes, counts and names of functions, never what was asked or proposed.
        "Fault", "Why", "Functions", "Round", "Group", "Area", "Family", "Skills", "Cause", "Knowledge", "Unseen", "Dimension", "Value", "Stage", "BuildTokens", "RunTokens",
    };

    public static bool IsSafe(string key, object? value) =>
        value switch
        {
            null => false,
            string text when key == HttpRoute => text.Length <= RouteMaxLength,
            string text => Code().IsMatch(text),
            Guid or bool or Enum or int or long or short or byte or double or float or decimal => true,
            IEnumerable list => list.Cast<object?>().All(item => item is string text && Code().IsMatch(text)),
            _ => false,
        };

    [GeneratedRegex(@"^(?!.*://)[A-Za-z0-9][A-Za-z0-9_.:/,\-]{0,199}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Code();
}
