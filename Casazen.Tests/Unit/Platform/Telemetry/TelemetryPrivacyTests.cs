using System.Diagnostics;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Web.Platform.Telemetry;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using Xunit;

namespace Casazen.Tests.Unit.Platform.Telemetry;

public class TelemetryPrivacyTests
{
    private const string Agents = "Casazen.Infrastructure.Agents.Services.AgentRunEngine";

    [Theory]
    [InlineData("ok", true)]
    [InlineData("deepseek-ai/DeepSeek-V3", true)]
    [InlineData("8d5f1c0e-7a52-4a7e-9d8f-2a3b4c5d6e7f", true)]
    [InlineData("mario@example.com", false)]
    [InlineData("https://hook.example.com/abc123", false)]
    [InlineData("La signora Rossi arriva tardi", false)]
    [InlineData("riga\nriga", false)]
    [InlineData("", false)]
    public void IsSafe_OnlyWhatLooksLikeACode(string value, bool safe) => Assert.Equal(safe, TelemetryAttributes.IsSafe(AgentTelemetryNames.Reason, value));

    [Fact]
    public void OnEnd_SpanOfALibrary_KeepsOnlyTheList()
    {
        using var source = new ActivitySource($"prova-{Guid.NewGuid():N}");
        using var listener = new ActivityListener { ShouldListenTo = heard => heard == source, Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded };
        ActivitySource.AddActivityListener(listener);
        using var activity = source.StartActivity("GET https://portale.example/feed?token=segreto", ActivityKind.Client)!;
        activity.SetTag("http.request.method", "GET").SetTag("url.full", "https://portale.example/feed?token=segreto").SetTag("server.address", "portale.example")
            .SetTag("gen_ai.input.messages", "Ciao, sono Mario").SetTag(AgentTelemetryNames.Reason, "Mario non risponde").SetTag("http.response.status_code", 200);
        activity.SetStatus(ActivityStatusCode.Error, "Mario Rossi non trovato");
        activity.TraceStateString = "utente=mario";

        using var processor = new SpanPrivacyProcessor();
        processor.OnEnd(activity);

        Assert.Equal(["casazen.peer", "http.request.method", "http.response.status_code"], activity.TagObjects.Select(tag => tag.Key).Order());
        Assert.Equal((ActivityStatusCode.Error, null, null), (activity.Status, activity.StatusDescription, activity.TraceStateString));
        Assert.Equal($"GET {TelemetryPeers.Other}", activity.DisplayName);
    }

    [Fact]
    public void OnEnd_Log_KeepsTheTemplateAndTheCodes()
    {
        var log = Written(logger => logger.LogError(
            new DomainConflictException("agent_busy", "Mario Rossi"), "Run {RunId} of {GuestName} stopped: {Reason}", Guid.Empty, "Mario Rossi", "Mario non risponde"));

        Assert.Equal("Run {RunId} of {GuestName} stopped: {Reason}", log.Body);
        Assert.Equal(["RunId", AgentTelemetryNames.Reason, AgentTelemetryNames.ErrorType, "{OriginalFormat}"], log.Attributes.Select(attribute => attribute.Key).Order(StringComparer.Ordinal));
        Assert.Contains(log.Attributes, attribute => attribute is { Key: AgentTelemetryNames.Reason, Value: "agent_busy" });
        Assert.DoesNotContain("Mario", log.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void OnEnd_LogPutTogetherWithItsValues_LosesTheText()
    {
        var name = string.Concat("Mario ", Guid.NewGuid().ToString("N"));

#pragma warning disable CA2254 // The mistake is the case to try.
        var log = Written(logger => logger.LogError($"Ospite {name} non trovato"));
#pragma warning restore CA2254

        Assert.Null(log.Body);
        Assert.Empty(log.Attributes);
    }

    [Theory]
    [InlineData(Agents, LogLevel.Information, true)]
    [InlineData(Agents, LogLevel.Debug, false)]
    [InlineData("Casazen.Web.Bookings.Controllers.BookingController", LogLevel.Warning, false)]
    [InlineData("Casazen.Web.Bookings.Controllers.BookingController", LogLevel.Error, true)]
    [InlineData("Casazen.Infrastructure.AgentsOfOthers", LogLevel.Information, false)]
    public void Wants_OnlyTheEngineAndTheErrors(string category, LogLevel level, bool wanted) => Assert.Equal(wanted, LogPrivacyProcessor.Wants(category, level));

    private static (string? Body, IReadOnlyList<KeyValuePair<string, object?>> Attributes, string Text) Written(Action<ILogger> write)
    {
        var last = new Last();
        using (var factory = LoggerFactory.Create(builder => builder.AddOpenTelemetry(options =>
        {
            options.IncludeFormattedMessage = true;
            options.AddProcessor(new LogPrivacyProcessor());
            options.AddProcessor(last);
        })))
            write(factory.CreateLogger(Agents));
        return last.Seen!.Value;
    }

    private sealed class Last : BaseProcessor<LogRecord>
    {
        public (string? Body, IReadOnlyList<KeyValuePair<string, object?>> Attributes, string Text)? Seen { get; private set; }

        public override void OnEnd(LogRecord data)
        {
            IReadOnlyList<KeyValuePair<string, object?>> attributes = [.. data.Attributes ?? []];
            Seen = (data.Body, attributes, $"{data.Body} {data.FormattedMessage} {data.Exception} {string.Join(' ', attributes)}");
        }
    }
}
