using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Agents.Services.Observability;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Casazen.Web.Platform.Telemetry;

/// <summary>
/// Runs before the exporter on every log: the template of the message, the codes and the identifiers of the closed list go through. The values put in the message, the text and the stack of
/// an exception stay on the standard output of the application.
/// </summary>
public sealed class LogPrivacyProcessor : BaseProcessor<LogRecord>
{
    private const string Template = "{OriginalFormat}";

    public override void OnEnd(LogRecord data)
    {
        ArgumentNullException.ThrowIfNull(data);

        var kept = new List<KeyValuePair<string, object?>>();
        string? template = null;
        foreach (var (key, value) in data.Attributes ?? [])
        {
            // Only a constant of the source code is interned: a message that was put together with its values already in it is not a template.
            if (key == Template)
                template = value is string text && string.IsInterned(text) is not null ? text : null;
            else if (TelemetryAttributes.OfLogs.Contains(key) && TelemetryAttributes.IsSafe(key, value))
                kept.Add(new KeyValuePair<string, object?>(key, value));
        }

        if (data.Exception is { } exception)
        {
            kept.Add(new KeyValuePair<string, object?>(AgentTelemetryNames.ErrorType, exception.GetType().FullName));
            if (exception is DomainException { Code: { } code })
                kept.Add(new KeyValuePair<string, object?>(AgentTelemetryNames.Reason, code));
        }

        if (template is not null)
            kept.Add(new KeyValuePair<string, object?>(Template, template));

        data.Exception = null;
        data.FormattedMessage = null;
        data.Attributes = kept;
        data.Body = template;
    }

    /// <summary>The engine of the agents says what it does, the rest of the application only what goes wrong.</summary>
    public static bool Wants(string? category, LogLevel level) =>
        level >= (IsOfAgents(category) ? LogLevel.Information : LogLevel.Error) && level != LogLevel.None;

    private static bool IsOfAgents(string? category) =>
        category is not null
        && (category.StartsWith("Casazen.Infrastructure.Agents.", StringComparison.Ordinal) || category.StartsWith("Casazen.Web.Agents.", StringComparison.Ordinal));
}
