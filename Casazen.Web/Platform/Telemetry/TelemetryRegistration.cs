using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services.Observability;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Casazen.Web.Platform.Telemetry;

/// <summary>
/// Traces, measures and error logs in the standard format, to the address the environment gives with OTEL_EXPORTER_OTLP_ENDPOINT. The exporters send from their own thread, keep little and
/// throw away what does not fit, so a destination that is slow, down or refuses never holds a run or a request.
/// </summary>
public static class TelemetryRegistration
{
    public const string ServiceName = "casazen-api";

    public static WebApplicationBuilder AddCasazenTelemetry(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var destination = TelemetryDestination.From(builder.Configuration);
        if (!destination.Any)
            return builder;

        builder.Configuration.AddInMemoryCollection(Settings(builder.Configuration));

        // Nothing but the identifier of the trace goes to whoever the application calls.
        Sdk.SetDefaultTextMapPropagator(new TraceContextPropagator());

        // One line for each send would fill the logs of the application.
        builder.Logging.AddFilter("System.Net.Http.HttpClient.Otlp", LogLevel.None);
        builder.Logging.AddFilter<OpenTelemetryLoggerProvider>((category, level) => destination.Logs && LogPrivacyProcessor.Wants(category, level));

        var telemetry = builder.Services.AddOpenTelemetry().ConfigureResource(resource => Describe(resource, builder));
        if (destination.Traces)
            telemetry.WithTracing(traces => Trace(traces, builder.Configuration));
        if (destination.Metrics)
        {
            telemetry.WithMetrics(metrics => metrics
                .AddMeter(AgentTelemetry.SourceName, AgentTelemetry.FrameworkSourceName)
                .AddView(TelemetryMetricViews.Of));
        }

        telemetry.WithLogging(
            logs => logs.AddProcessor(new LogPrivacyProcessor()),
            options =>
            {
                options.IncludeFormattedMessage = false;
                options.IncludeScopes = false;
            });
        telemetry.UseOtlpExporter();
        return builder;
    }

    private static void Trace(TracerProviderBuilder traces, IConfiguration configuration)
    {
        var ratio = configuration.GetSection(AgentObservabilityOptions.SectionName).GetValue(nameof(AgentObservabilityOptions.HttpSampleRatio), new AgentObservabilityOptions().HttpSampleRatio);
        traces
            .AddSource(AgentTelemetry.SourceName, AgentTelemetry.FrameworkSourceName)
            .SetSampler(new TelemetrySampler(ratio))
            .AddAspNetCoreInstrumentation(options =>
            {
                options.EnableAspNetCoreSignalRSupport = false;
                options.EnableRazorComponentsSupport = false;
                options.Filter = context => TelemetrySampler.Keeps(context.Request.Path, ratio);
            })
            .AddHttpClientInstrumentation()
            .AddProcessor(new SpanPrivacyProcessor());
    }

    private static Dictionary<string, string?> Settings(IConfiguration configuration)
    {
        var settings = new Dictionary<string, string?>
        {
            // The events of a span hold the text of the exceptions and, when a library is asked to, the messages of the AI. The attributes of a link are of no use here.
            ["OTEL_SPAN_EVENT_COUNT_LIMIT"] = "0",
            ["OTEL_LINK_ATTRIBUTE_COUNT_LIMIT"] = "0",
        };
        Default("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf");
        Default("OTEL_EXPORTER_OTLP_COMPRESSION", "gzip");
        Default("OTEL_METRIC_EXPORT_INTERVAL", "60000");
        return settings;

        void Default(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(configuration[key]))
                settings[key] = value;
        }
    }

    // The variables of the environment are read last, so OTEL_SERVICE_NAME and OTEL_RESOURCE_ATTRIBUTES win over what is found here.
    private static void Describe(ResourceBuilder resource, WebApplicationBuilder builder) =>
        resource
            .AddService(ServiceName, serviceInstanceId: builder.Configuration["RAILWAY_REPLICA_ID"] is { Length: > 0 } replica ? replica : Guid.NewGuid().ToString("N"))
            .AddAttributes([new KeyValuePair<string, object>("deployment.environment.name", EnvironmentName(builder))])
            .AddEnvironmentVariableDetector();

    private static string EnvironmentName(WebApplicationBuilder builder) =>
        builder.Configuration["RAILWAY_ENVIRONMENT_NAME"] is { Length: > 0 } name ? name : builder.Environment.EnvironmentName.ToLowerInvariant();
}
