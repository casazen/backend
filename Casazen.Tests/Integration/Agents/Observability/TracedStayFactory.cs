using Casazen.Core.Features;
using Casazen.Tests.Integration.Agents.Stays;
using Casazen.Tests.Integration.Platform.Telemetry;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Casazen.Tests.Integration.Agents.Observability;

/// <summary>The application that looks after stays and guests, sending what it measures to an address that keeps it.</summary>
public sealed class TracedStayFactory : StaySimulationFactory
{
    public const string TraceUrl = "https://grafana.example/trace/{traceId}";

    internal OtlpCollector Collector { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", Collector.Address);
        builder.UseSetting("OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT", "true");
        builder.UseSetting("OTEL_SEMCONV_STABILITY_OPT_IN", "gen_ai_latest_experimental");
        builder.UseSetting("AgentObservability:HttpSampleRatio", "1");
        builder.UseSetting("AgentObservability:TraceUrlTemplate", TraceUrl);
        builder.UseSetting($"Features:{FeatureFlags.AgentObservability}", "true");
        builder.UseSetting($"Features:{FeatureFlags.StaffConsole}", "true");
    }

    internal void Flush()
    {
        Services.GetRequiredService<TracerProvider>().ForceFlush();
        Services.GetRequiredService<MeterProvider>().ForceFlush();
        Services.GetRequiredService<LoggerProvider>().ForceFlush();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Collector.Dispose();
    }
}
