using System.Diagnostics;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Evaluations;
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

    [Fact]
    public void OnEnd_CaseOfATraining_KeepsItsCodes_AndNothingOfTheRequestOrOfThePlan()
    {
        const string Request = "Scrivi a Ginevra Quaranta che la casa è pronta";
        var round = new AgentEvaluation { Set = AgentEvaluationSet.Train, StartCode = "giro-1" };
        var result = new AgentEvaluationResult
        {
            Key = "ospiti-001",
            ErrorCode = AgentEvaluationReasons.WrongOutcome,
            Expected = "proposal",
            Actual = "asking",
            Tokens = 900,
            BuildTokens = 900,
            Calls = 2,
            Area = "ospiti",
            Family = "ospiti.pronta",
            Kind = "clear",
            Skills = ["domain", "product"],
            Cause = "question",
            Cards = ["ospiti.pronta"],
            Tools = ["guests.message", "supplier.request"],
            Answer = Request,
            Refusals = [Request],
            Why = $"expected_proposal, said_missing:guests.sing, {Request}",
        };

        var fault = Written(logger => new EvaluationLog(logger, round).Case(result));
        var played = Written(logger => new EvaluationLog(new FirstLine(logger), round).Case(result));
        var group = Written(logger => new EvaluationLog(new FirstLine(logger), round).Groups([result]));

        Assert.All([fault, played, group], line => Assert.All(new[] { "Ginevra", "pronta che", "Scrivi" }, word => Assert.DoesNotContain(word, line.Text, StringComparison.Ordinal)));
        Holds(fault, ("Case", "ospiti-001"), ("Fault", "wrong_outcome"), ("Why", "expected_proposal,said_missing:guests.sing"), ("Functions", "guests.message,supplier.request"));
        Holds(
            played, ("Round", "giro-1"), ("Group", "train"), ("Area", "ospiti"), ("Family", "ospiti.pronta"), ("Kind", "clear"), ("Skills", "domain,product"), ("Cause", "question"), ("Knowledge", "ospiti.pronta"),
            ("Unseen", "false"), ("Calls", 2), ("BuildTokens", 900L), ("RunTokens", 0L), ("Tokens", 900L), ("Outcome", "wrong_outcome"));
        Holds(group, ("Round", "giro-1"), ("Group", "train"), ("Dimension", "area"), ("Value", "ospiti"), ("Right", 0), ("Cases", 1), ("Tokens", 900L));
    }

    [Fact]
    public void Logs_OfTheNeedlessQuestions_SayWhereTheyAreBorn_AmongTheCasesThatWerePlayed()
    {
        var round = new AgentEvaluation { Id = Guid.NewGuid(), Set = AgentEvaluationSet.Exam, StartCode = "esame-1" };
        var asked = new AgentEvaluationResult { Key = "ospiti-001", ErrorCode = AgentEvaluationReasons.WrongOutcome, Cause = EvaluationCause.UnneededQuestion, Why = EvaluationCause.UnneededAt(BuilderQuestionStages.Act) };
        var notPlayed = new AgentEvaluationResult { Key = "ospiti-002", ErrorCode = AgentEvaluationReasons.NotRun };

        var line = Written(logger => new EvaluationLog(logger, round).Groups([asked, notPlayed]));

        Holds(line, ("Questions", 1), ("Cases", 1), ("Stage", "act"));
    }

    private static void Holds((string? Body, IReadOnlyList<KeyValuePair<string, object?>> Attributes, string Text) line, params (string Key, object Value)[] expected) =>
        Assert.All(expected, one => Assert.Contains(line.Attributes, attribute => attribute.Key == one.Key && Equals(attribute.Value, one.Value)));

    /// <summary>The helper looks at the last line that was written: here the first is the one that matters.</summary>
    private sealed class FirstLine(ILogger logger) : ILogger
    {
        private bool _written;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!_written)
                logger.Log(logLevel, eventId, state, exception, formatter);
            _written = true;
        }
    }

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
