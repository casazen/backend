namespace Casazen.Web.Platform.Telemetry;

/// <summary>Which signals this environment sends out, from the standard OTEL_* variables. With no address nothing is registered, so nothing is measured, sent or paid for.</summary>
public sealed record TelemetryDestination(bool Traces, bool Metrics, bool Logs)
{
    private const string Endpoint = "OTEL_EXPORTER_OTLP_ENDPOINT";

    public bool Any => Traces || Metrics || Logs;

    public static TelemetryDestination From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // The .NET SDK does not read the general switch of the standard, so it is read here.
        return bool.TryParse(configuration["OTEL_SDK_DISABLED"], out var off) && off
            ? new TelemetryDestination(false, false, false)
            : new TelemetryDestination(Sends("TRACES"), Sends("METRICS"), Sends("LOGS"));

        bool Sends(string signal) =>
            !string.Equals(configuration[$"OTEL_{signal}_EXPORTER"]?.Trim(), "none", StringComparison.OrdinalIgnoreCase)
            && (IsAddress(configuration[$"OTEL_EXPORTER_OTLP_{signal}_ENDPOINT"]) || IsAddress(configuration[Endpoint]));
    }

    // A wrong address is no address: the tracing never stops the application from starting.
    private static bool IsAddress(string? value) => Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var address) && address.Scheme is "http" or "https";
}
