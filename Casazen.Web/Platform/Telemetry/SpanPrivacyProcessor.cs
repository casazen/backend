using System.Diagnostics;
using Casazen.Infrastructure.Agents.Services.Observability;
using OpenTelemetry;

namespace Casazen.Web.Platform.Telemetry;

/// <summary>Runs before the exporter on every span, of the application and of the libraries: only the closed list goes through, and the name is made again from it.</summary>
public sealed class SpanPrivacyProcessor : BaseProcessor<Activity>
{
    private const string ServerAddress = "server.address";

    public override void OnEnd(Activity data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!data.Recorded)
            return;

        if (data.Kind == ActivityKind.Client && data.GetTagItem(TelemetryAttributes.HttpMethod) is not null)
            data.SetTag(AgentTelemetryNames.Peer, TelemetryPeers.Of(data.GetTagItem(ServerAddress) as string));

        foreach (var tag in data.TagObjects.ToArray())
        {
            if (!TelemetryAttributes.OfSpans.Contains(tag.Key) || !TelemetryAttributes.IsSafe(tag.Key, tag.Value))
                data.SetTag(tag.Key, null);
        }

        data.DisplayName = NameOf(data);

        // The description of a status is the text of an error.
        data.SetStatus(data.Status);
        data.TraceStateString = null;
    }

    private static string NameOf(Activity data)
    {
        if (data.Source.Name == AgentTelemetry.SourceName)
            return data.OperationName;
        if (data.GetTagItem(TelemetryAttributes.HttpMethod) is string method)
            return $"{method} {data.GetTagItem(TelemetryAttributes.HttpRoute) ?? data.GetTagItem(AgentTelemetryNames.Peer) ?? "other"}";
        return data.GetTagItem(TelemetryAttributes.GenAiOperation) is string operation
            ? $"{operation} {data.GetTagItem(TelemetryAttributes.GenAiModel)}".TrimEnd()
            : data.Source.Name;
    }
}
