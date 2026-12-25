using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Infrastructure.Agents.External;
using Casazen.Web.Platform.Telemetry;
using Microsoft.Extensions.AI;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentFrameworkTests
{
    private const string TracingSource = "Casazen.Agents";

    private static readonly Guid OrgId = Guid.NewGuid();

    private static readonly AgentToolDescriptor Request = new(
        "supplier.request", 1, AgentToolEffect.ExternalSend, "agents.write", null,
        """{"type":"object","properties":{"supplier":{"type":"string"},"text":{"type":"string"}},"required":["supplier","text"],"additionalProperties":false}""",
        AgentConfirmation.OverLimit, "Asks a supplier.");

    // The variable of the libraries that turns prompts and answers on in the tracing is read once, before the first test: the proofs below hold with it on.
    [ModuleInitializer]
    internal static void AskTheLibrariesToTraceTheTexts() => Environment.SetEnvironmentVariable("OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT", "true");

    [Fact]
    public async Task DecideAsync_ToolChosen_GoesBackToTheEngineWithoutRunning()
    {
        var client = new FakeChatClient(Call("call_1", new() { ["supplier"] = "s1", ["text"] = "Domani?" }), new ChatResponse(new ChatMessage(ChatRole.Assistant, "Fatto")));
        var setup = Over(client);

        var reply = await setup.Model.DecideAsync(Ask("Chiedi la pulizia"), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.ToolCall, "supplier.request", "call_1"), (reply.Kind, reply.ToolName, reply.ToolCallId));
        Assert.Equal("Domani?", reply.Arguments!.Value.GetProperty("text").GetString());
        var (_, options) = Assert.Single(client.Calls);
        var tool = Assert.Single(options.Tools!);
        Assert.IsAssignableFrom<AIFunctionDeclaration>(tool);
        Assert.IsNotAssignableFrom<AIFunction>(tool);
        Assert.False(options.AllowMultipleToolCalls);
        Assert.Null(options.ConversationId);
    }

    [Fact]
    public async Task DecideAsync_TwoQuestions_TheSecondKnowsNothingOfTheFirst()
    {
        var client = new FakeChatClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, "uno")), new ChatResponse(new ChatMessage(ChatRole.Assistant, "due")));
        var setup = Over(client);

        await setup.Model.DecideAsync(Ask("Prima domanda"), CancellationToken.None);
        await setup.Model.DecideAsync(Ask("Seconda domanda"), CancellationToken.None);

        Assert.Equal(["Prima domanda", "Seconda domanda"], client.Calls.Select(call => Assert.Single(call.Messages).Text));
    }

    [Fact]
    public async Task DecideAsync_AfterARestart_TheSavedStepsMakeTheSameConversation()
    {
        IReadOnlyList<AgentModelMessage> saved =
        [
            new(AgentModelRole.User, "Chiedi la pulizia"),
            new(AgentModelRole.Assistant, "Chiedo", "call_1", "supplier.request", """{"supplier":"s1","text":"Domani?"}"""),
            new(AgentModelRole.Tool, """{"accepted":true}""", "call_1", "supplier.request"),
        ];
        var before = new FakeChatClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        var after = new FakeChatClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        await Over(before).Model.DecideAsync(Ask("x") with { Messages = saved }, CancellationToken.None);
        await Over(after).Model.DecideAsync(Ask("x") with { Messages = saved }, CancellationToken.None);

        var sent = before.Calls[0].Messages;
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool], sent.Select(message => message.Role));
        Assert.Equal("s1", Assert.IsType<FunctionCallContent>(sent[1].Contents[1]).Arguments!["supplier"]!.ToString());
        Assert.Equal("""{"accepted":true}""", Assert.IsType<FunctionResultContent>(sent[2].Contents[0]).Result);
        Assert.Equal(Written(sent), Written(after.Calls[0].Messages));
    }

    [Fact]
    public async Task DecideAsync_NoUsageInTheAnswer_ChargesTheEstimate()
    {
        var setup = Over(new FakeChatClient(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Va bene, chiedo la pulizia per domani"))));

        var reply = await setup.Model.DecideAsync(Ask("Vai"), CancellationToken.None);

        Assert.Equal(setup.Reserved[0] - 700, reply.PromptTokens);
        Assert.InRange(reply.CompletionTokens, 5, 50);
        Assert.Equal([(long)reply.PromptTokens + reply.CompletionTokens], setup.Settled);
    }

    [Fact]
    public async Task DecideAsync_ProviderSilent_EndsAtTheTimeLimitOfTheCall()
    {
        var setup = Over(new FakeChatClient(async ct =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("never");
        }), timeout: TimeSpan.FromMilliseconds(100));

        var reply = await setup.Model.DecideAsync(Ask("Vai"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal((AgentModelReplyKind.Unavailable, AgentModelReasons.ProviderTimeout), (reply.Kind, reply.Text));
        Assert.Equal([setup.Reserved[0] - 700], setup.Settled);
    }

    [Fact]
    public async Task DecideAsync_CancelledDuringTheCall_RaisesTheCancellationOfTheCallerAndSettles()
    {
        using var stop = new CancellationTokenSource();
        var setup = Over(new FakeChatClient(async ct =>
        {
            await stop.CancelAsync();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("never");
        }));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => setup.Model.DecideAsync(Ask("Vai"), stop.Token).WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Single(setup.Settled);
    }

    [Fact]
    public async Task DecideAsync_Tracing_TellsTheCallAndNeverTheTexts()
    {
        using var tracing = new Tracing("trace-ok");
        var answer = Call("call_1", new() { ["supplier"] = "arg-secret", ["text"] = "arg-secret" }, "answer-secret");
        answer.Usage = new UsageDetails { InputTokenCount = 90, OutputTokenCount = 10 };
        var setup = Over(new FakeChatClient(answer), model: "trace-ok");

        var reply = await setup.Model.DecideAsync(Ask("prompt-secret") with { System = "system-secret" }, CancellationToken.None);

        Assert.Equal(AgentModelReplyKind.ToolCall, reply.Kind);
        var span = Assert.Single(tracing.Spans);
        string[] told = ["gen_ai.operation.name", "gen_ai.provider.name", "gen_ai.request.model", "gen_ai.usage.input_tokens", "gen_ai.usage.output_tokens"];
        Assert.Equal(["invoke_agent", "deepseek", "trace-ok", "90", "10"], told.Select(tag => span.GetTagItem(tag)?.ToString()));
        Assert.NotEmpty(tracing.Measures);
        Assert.DoesNotContain("secret", tracing.Everything(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Asks a supplier", tracing.Everything(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DecideAsync_ProviderFails_TheErrorOfTheProviderStaysOutOfTracingLogsAndAnswer(bool exported)
    {
        using var exporter = exported ? Sdk.CreateTracerProviderBuilder().AddSource(TracingSource).AddProcessor(new SpanPrivacyProcessor()).Build() : null;
        using var tracing = new Tracing("trace-error");
        var setup = Over(
            new FakeChatClient(_ => throw new HttpRequestException("sk-secret refused at https://secret.example", new InvalidOperationException("body-secret"))), model: "trace-error");

        var reply = await setup.Model.DecideAsync(Ask("Vai"), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, AgentModelReasons.ProviderError), (reply.Kind, reply.Text));
        var span = Assert.Single(tracing.Spans);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        // An exporter works on the spans of the whole process, so one started by a test that runs alongside takes the description away here too.
        Assert.Contains(span.StatusDescription, new[] { AgentModelReasons.ProviderError, null });
        Assert.DoesNotContain("secret", tracing.Everything(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(nameof(HttpRequestException), setup.Logger.AllOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", setup.Logger.AllOutput, StringComparison.OrdinalIgnoreCase);
    }

    private static AgentModelSetup Over(FakeChatClient client, string model = "fake", TimeSpan? timeout = null) => new(
        new AiOptions { Provider = AiOptions.DeepSeekProvider, ApiKey = "sk-secret", Model = model, OpenAiBaseUrl = "https://secret.example/v1" },
        new FakeConnector(new AgentProviderConnection(client, "fake", timeout ?? TimeSpan.FromSeconds(30), options => [options])));

    private static AgentModelRequest Ask(string text) =>
        new(OrgId, "Sei un agente", [new AgentModelMessage(AgentModelRole.User, text)], [Request], null, AiModelTier.Economy, 700, AgentTokenPurposes.Agents);

    private static ChatResponse Call(string id, Dictionary<string, object?> arguments, string? text = null)
    {
        var call = new FunctionCallContent(id, "supplier__request", arguments);
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, text is null ? [call] : [new TextContent(text), call])) { FinishReason = ChatFinishReason.ToolCalls };
    }

    private static string Written(IEnumerable<ChatMessage> messages) => System.Text.Json.JsonSerializer.Serialize(messages, AIJsonUtilities.DefaultOptions);

    private sealed class FakeConnector(AgentProviderConnection connection) : IAgentProviderConnector
    {
        public AgentProviderConnection Connect(AiOptions config) => connection;
    }

    private sealed class FakeChatClient(Func<int, CancellationToken, Task<ChatResponse>> answer) : IChatClient
    {
        public FakeChatClient(params ChatResponse[] answers)
            : this((call, _) => Task.FromResult(answers[call]))
        {
        }

        public FakeChatClient(Func<CancellationToken, Task<ChatResponse>> answer)
            : this((_, ct) => answer(ct))
        {
        }

        public List<(List<ChatMessage> Messages, ChatOptions Options)> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(([.. messages], options!));
            return answer(Calls.Count - 1, cancellationToken);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class Tracing : IDisposable
    {
        private readonly ActivityListener _spans;

        private readonly MeterListener _meters = new();

        public Tracing(string model)
        {
            _spans = new ActivityListener
            {
                ShouldListenTo = source => source.Name == TracingSource,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = span =>
                {
                    if (Equals(span.GetTagItem("gen_ai.request.model"), model))
                        Spans.Add(span);
                },
            };
            ActivitySource.AddActivityListener(_spans);

            _meters.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == TracingSource)
                    listener.EnableMeasurementEvents(instrument);
            };
            _meters.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Measured(model, instrument, value, tags));
            _meters.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Measured(model, instrument, value, tags));
            _meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Measured(model, instrument, value, tags));
            _meters.Start();
        }

        public List<Activity> Spans { get; } = [];

        public List<string> Measures { get; } = [];

        public string Everything() => string.Join('\n', Measures.Concat(Spans.SelectMany(span =>
            span.TagObjects.Concat(span.Events.SelectMany(item => item.Tags)).Select(tag => $"{tag.Key}={tag.Value}")
                .Append(span.DisplayName).Append(span.StatusDescription ?? string.Empty).Concat(span.Events.Select(item => item.Name)))));

        public void Dispose()
        {
            _spans.Dispose();
            _meters.Dispose();
        }

        private void Measured<T>(string model, Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var written = tags.ToArray();
            if (written.Any(tag => tag.Key == "gen_ai.request.model" && Equals(tag.Value, model)))
                lock (Measures)
                    Measures.Add($"{instrument.Name} {value} {string.Join(' ', written.Select(tag => $"{tag.Key}={tag.Value}"))}");
        }
    }
}
