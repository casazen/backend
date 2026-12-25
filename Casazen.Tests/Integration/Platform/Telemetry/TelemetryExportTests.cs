using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Web.Platform.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Xunit;

namespace Casazen.Tests.Integration.Platform.Telemetry;

/// <summary>What leaves the application, read from the wire, when the libraries try to say more than they may.</summary>
[Collection(Name)]
public sealed class TelemetryExportTests
{
    public const string Name = "Telemetry on the wire";

    private const string Person = "Zenobia Quattrocchi";
    private const string Email = "zenobia.quattrocchi@example.com";
    private const string Token = "tok_segreto_9f8e7d";
    private const string Words = "Il codice della porta è 7731";
    private const string UserId = "auth0|persona-vera-123";
    private const string Agents = "Casazen.Infrastructure.Agents.Services.Prova";

    private static readonly string[] Forbidden = [Person, "Zenobia", "zenobia", Email, "example.com", Token, Words, "7731", UserId, "persona-vera"];

    private static readonly ActivitySource Framework = new(AgentTelemetry.FrameworkSourceName);
    private static readonly ActivitySource Engine = new(AgentTelemetry.SourceName);

    [Fact]
    public async Task Traces_LibrariesThatWriteContents_SendOnlyTheClosedList()
    {
        using var collector = new OtlpCollector();
        await using var app = await StartAsync(
            collector,
            // The words with which each library is asked to write the contents too.
            ("OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT", "true"), ("OTEL_SEMCONV_STABILITY_OPT_IN", "gen_ai_latest_experimental"),
            ("OTEL_DOTNET_EXPERIMENTAL_HTTPCLIENT_DISABLE_URL_QUERY_REDACTION", "true"), ("OTEL_DOTNET_EXPERIMENTAL_ASPNETCORE_DISABLE_URL_QUERY_REDACTION", "true"),
            ("AgentObservability:HttpSampleRatio", "1"));
        using var http = new HttpClient();

        string traceId;
        using (var run = Engine.StartActivity(AgentTelemetry.Run)!)
        {
            traceId = run.TraceId.ToHexString();
            run.SetTag(AgentTelemetryNames.Specialist, "bookings").SetTag(AgentTelemetryNames.Reason, Words).SetTag("customer.name", Person);
            using (var chat = Framework.StartActivity($"chat {Person}", ActivityKind.Client)!)
            {
                chat.SetTag("gen_ai.operation.name", "chat").SetTag("gen_ai.request.model", "simulated").SetTag("gen_ai.usage.input_tokens", 12)
                    .SetTag("gen_ai.input.messages", $"[{{\"content\":\"{Words}\"}}]").SetTag("gen_ai.output.messages", Person).SetTag("gen_ai.system_instructions", Words)
                    .SetTag("gen_ai.tool.definitions", Email).SetTag("gen_ai.conversation.id", UserId).SetTag("enduser.id", UserId).SetTag("server.address", $"{Token}.example.com");
                chat.AddEvent(new ActivityEvent("gen_ai.user.message", tags: new ActivityTagsCollection { ["content"] = Words }));
                chat.AddException(new InvalidOperationException($"{Person}: {Words}"));
                chat.SetStatus(ActivityStatusCode.Error, $"{Email} not found");
                chat.TraceStateString = $"casazen={Token}";
            }

            using var answer = await http.GetAsync($"{app.Urls.First()}/api/portal/{Token}?email={Email}");
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        }

        // The answer reaches the caller before the server closes its own span: only a stopped server has written them all.
        await app.StopAsync();
        app.Services.GetRequiredService<TracerProvider>().ForceFlush();

        var spans = collector.Spans.Where(span => span.TraceId == traceId).ToList();
        Assert.All(spans, span => Assert.Empty(span.Attributes.Keys.Except(TelemetryAttributes.OfSpans)));
        Assert.All(spans, span => Assert.Equal((0, string.Empty, string.Empty), (span.Events, span.StatusMessage, span.TraceState)));
        Assert.All(Forbidden, secret => Assert.DoesNotContain(secret, collector.Everything, StringComparison.Ordinal));

        var root = Assert.Single(spans, span => span.Name == AgentTelemetry.Run);
        Assert.Equal(("bookings", null), (root[AgentTelemetryNames.Specialist], root[AgentTelemetryNames.Reason]));
        var asked = Assert.Single(spans, span => span.Name == "chat simulated");
        Assert.Equal((root.SpanId, "12"), (asked.ParentId, asked["gen_ai.usage.input_tokens"]));
        var call = Assert.Single(spans, span => span[AgentTelemetryNames.Peer] is not null);
        Assert.Equal(("GET external", TelemetryPeers.Other, "200"), (call.Name, call[AgentTelemetryNames.Peer], call[TelemetryAttributes.HttpStatus]));
        Assert.Contains(collector.Spans, span => span.Name == "GET /api/portal/{token}" && span[TelemetryAttributes.HttpRoute] == "/api/portal/{token}");
        Assert.Equal(["gzip"], collector.Encodings);
    }

    [Fact]
    public async Task Logs_FreeWordsAndExceptions_StayHome()
    {
        using var collector = new OtlpCollector();
        await using var app = await StartAsync(collector);
        var logs = app.Services.GetRequiredService<ILoggerFactory>();
        var agents = logs.CreateLogger(Agents);
        var others = logs.CreateLogger("Casazen.Infrastructure.Bookings.Services.Prova");
        var run = Guid.NewGuid();

        string traceId;
        using (var activity = Engine.StartActivity(AgentTelemetry.Run)!)
        {
            traceId = activity.TraceId.ToHexString();
            agents.LogInformation("Run {RunId} asked {Tool} for {Guest}", run, "bookings.list", Person);
        }

        agents.LogWarning(new DomainConflictException("dates_taken", "Key", Person), "Run {RunId} could not write: {Reason}", run, Words);
        agents.LogDebug("Nothing of {RunId}", run);
        others.LogInformation("Booking of {Guest}", Person);
        others.LogError(new InvalidOperationException($"{Person} {Token}"), "Booking {BookingId} of {Email} failed", Guid.NewGuid(), Email);
#pragma warning disable CA2254
        // With a value known only while it runs: of constants alone the compiler makes one constant.
        agents.LogInformation($"Somebody put {Person} of {run} in the message");
#pragma warning restore CA2254
        app.Services.GetRequiredService<LoggerProvider>().ForceFlush();

        var sent = collector.Logs;
        Assert.All(Forbidden, secret => Assert.DoesNotContain(secret, collector.Everything, StringComparison.Ordinal));
        var asked = Assert.Single(sent, log => log.Body == "Run {RunId} asked {Tool} for {Guest}");
        Assert.Equal((run.ToString(), "bookings.list", traceId), (asked.Attributes["RunId"], asked.Attributes["Tool"], asked.TraceId));
        Assert.False(asked.Attributes.ContainsKey("Guest"));
        var refused = Assert.Single(sent, log => log.Body == "Run {RunId} could not write: {Reason}");
        Assert.Equal((typeof(DomainConflictException).FullName, "dates_taken"), (refused.Attributes[AgentTelemetryNames.ErrorType], refused.Attributes[AgentTelemetryNames.Reason]));
        Assert.False(refused.Attributes.ContainsKey("Reason"));
        Assert.Contains(sent, log => log.Body == "Booking {BookingId} of {Email} failed" && log.Attributes[AgentTelemetryNames.ErrorType] == typeof(InvalidOperationException).FullName);
        Assert.DoesNotContain(sent, log => log.Body.StartsWith("Booking of", StringComparison.Ordinal) || log.Body.StartsWith("Nothing", StringComparison.Ordinal));
        Assert.All(sent, log => Assert.Empty(log.Attributes.Keys.Except(
            TelemetryAttributes.OfLogs).Except([AgentTelemetryNames.ErrorType, AgentTelemetryNames.Reason, "{OriginalFormat}"])));
    }

    [Fact]
    public async Task Metrics_LabelWithEndlessValues_StopsAtTheCeiling()
    {
        const int Values = 5_000;
        using var collector = new OtlpCollector();
        await using var app = await StartAsync(collector);
        using var meter = new Meter(AgentTelemetry.SourceName);
        var calls = meter.CreateCounter<long>(AgentMetrics.ToolCalls);
        var notListed = meter.CreateCounter<long>("casazen.agents.by_customer");

        for (var i = 0; i < Values; i++)
        {
            calls.Add(1, new(AgentTelemetryNames.Tool, $"tool{i}"), new(AgentTelemetryNames.Outcome, "ok"), new(AgentTelemetryNames.Org, Guid.NewGuid()), new("person", Person));
            notListed.Add(1, new KeyValuePair<string, object?>(AgentTelemetryNames.Org, Guid.NewGuid()));
        }

        app.Services.GetRequiredService<MeterProvider>().ForceFlush();

        var points = collector.Points;
        var ceiling = TelemetryMetricViews.Of(calls).CardinalityLimit!.Value;
        var mine = points.Where(point => point.Metric == AgentMetrics.ToolCalls).ToList();
        Assert.InRange(mine.Count, 2, ceiling + 1);
        Assert.Contains(mine, point => point.Attributes.ContainsKey("otel.metric.overflow"));
        Assert.True(mine.Sum(point => point.Value) >= Values);
        Assert.InRange(points.Count, 1, TelemetryMetricViews.MaxSeries);
        Assert.DoesNotContain(points, point => point.Metric == "casazen.agents.by_customer");
        Assert.All(points, point => Assert.Empty(point.Attributes.Keys.Except(TelemetryMetricViews.Labels).Except(["otel.metric.overflow"])));
        Assert.All(Forbidden, secret => Assert.DoesNotContain(secret, collector.Everything, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Resource_SaysServiceAndEnvironment_AndTheVariablesWin()
    {
        using var collector = new OtlpCollector();
        await using (var app = await StartAsync(collector, ("RAILWAY_ENVIRONMENT_NAME", "test")))
            await EmitAsync(app);
        Assert.All(collector.Spans, span => Assert.Equal((TelemetryRegistration.ServiceName, "test"), (span.Resource["service.name"], span.Resource["deployment.environment.name"])));

        using var other = new OtlpCollector();
        await using (var app = await StartAsync(other, ("RAILWAY_ENVIRONMENT_NAME", "test"), ("OTEL_SERVICE_NAME", "casazen-prova"), ("OTEL_RESOURCE_ATTRIBUTES", "deployment.environment.name=altro")))
            await EmitAsync(app);
        Assert.All(other.Spans, span => Assert.Equal(("casazen-prova", "altro"), (span.Resource["service.name"], span.Resource["deployment.environment.name"])));
        Assert.NotEmpty(other.Spans);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(null)]
    public async Task Destination_RefusesOrIsDown_NobodyWaitsAndNobodyComplains(HttpStatusCode? answer)
    {
        using var collector = new OtlpCollector { Answer = answer ?? HttpStatusCode.OK, Delay = TimeSpan.FromSeconds(5) };
        var lines = new LogLines();
        var address = answer is null ? $"http://127.0.0.1:{OtlpCollector.FreePort()}" : collector.Address;
        await using var app = await StartAsync(address, lines);
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(Agents);

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 20_000; i++)
        {
            using var run = Engine.StartActivity(AgentTelemetry.Run);
            run?.SetTag(AgentTelemetryNames.StepNumber, i);
            if (i % 100 == 0)
                logger.LogInformation("Step {Count}", i);
        }

        // Every span costs microseconds: the ones the destination does not take are thrown away.
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(lines.Lines, line => line.Contains("otlp", StringComparison.OrdinalIgnoreCase) || line.Contains("OpenTelemetry", StringComparison.Ordinal) || line.Contains("127.0.0.1", StringComparison.Ordinal));
    }

    private static Task EmitAsync(WebApplication app)
    {
        using (Engine.StartActivity(AgentTelemetry.Run))
        {
        }

        app.Services.GetRequiredService<TracerProvider>().ForceFlush();
        return Task.CompletedTask;
    }

    private static Task<WebApplication> StartAsync(OtlpCollector collector, params (string Key, string Value)[] settings) => StartAsync(collector.Address, null, settings);

    private static async Task<WebApplication> StartAsync(string address, ILoggerProvider? lines, params (string Key, string Value)[] settings)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.AddInMemoryCollection(settings.Append(("OTEL_EXPORTER_OTLP_ENDPOINT", address)).ToDictionary(setting => setting.Item1, setting => (string?)setting.Item2));
        builder.Logging.ClearProviders();
        if (lines is not null)
            builder.Logging.AddProvider(lines).SetMinimumLevel(LogLevel.Information);
        builder.AddCasazenTelemetry();
        var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.MapGet("/api/portal/{token}", (string token) => $"{token}: {Words}");
        await app.StartAsync();
        return app;
    }
}

[CollectionDefinition(TelemetryExportTests.Name, DisableParallelization = true)]
public sealed class TelemetryOnTheWire;

/// <summary>The standard output of the application.</summary>
internal sealed class LogLines : ILoggerProvider
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();

    public IReadOnlyCollection<string> Lines => _lines;

    public ILogger CreateLogger(string categoryName) => new Line(_lines, categoryName);

    public void Dispose()
    {
    }

    private sealed class Line(System.Collections.Concurrent.ConcurrentQueue<string> lines, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception}");
    }
}
