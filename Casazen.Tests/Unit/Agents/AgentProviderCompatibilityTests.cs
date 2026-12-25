using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Tests.Fixtures;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

/// <summary>The answers DeepSeek documents (api-docs.deepseek.com), given by a real HTTP server on this machine.</summary>
public class AgentProviderCompatibilityTests
{
    private const string OutputSchema = """{"type":"object","properties":{"urgent":{"type":"boolean"}},"required":["urgent"],"additionalProperties":false}""";

    private static readonly AgentToolDescriptor FindWindow = new(
        "cleaning.find_window", 1, AgentToolEffect.Read, "agents.read", null,
        """{"type":"object","properties":{"bookingId":{"type":"string"}},"required":["bookingId"],"additionalProperties":false}""",
        AgentConfirmation.Never, "Finds when the house is free.");

    [Fact]
    public async Task DeepSeek_ToolCallWithReasoning_IsOneDecisionWithoutTheReasoning()
    {
        // While a request waits for its turn the server sends empty lines before the body.
        await using var server = await LocalAiServer.StartAsync(LocalAiServer.Json(200, "\n\n\n" + Completion("tool_calls", new
        {
            role = "assistant",
            content = "",
            reasoning_content = "L'ospite parte alle dieci",
            tool_calls = new[] { new { index = 0, id = "call_0_a1b2", type = "function", function = new { name = "cleaning__find_window", arguments = """{"bookingId": "b1"}""" } } },
        })));
        var setup = DeepSeek(server);

        var reply = await setup.Model.DecideAsync(Ask() with { Tools = [FindWindow] }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.ToolCall, "cleaning.find_window", "call_0_a1b2", null), (reply.Kind, reply.ToolName, reply.ToolCallId, reply.Text));
        Assert.Equal("b1", reply.Arguments!.Value.GetProperty("bookingId").GetString());
        Assert.Equal((90, 10), (reply.PromptTokens, reply.CompletionTokens));
        var (path, sent, headers) = Assert.Single(server.Requests);
        Assert.Equal(("/v1/chat/completions", "Bearer sk-test"), (path, headers["Authorization"]));
        using var body = JsonDocument.Parse(sent);
        Assert.Equal(
            ["max_tokens", "messages", "model", "temperature", "thinking", "tool_choice", "tools"],
            body.RootElement.EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal));
        Assert.Equal("""{"type":"disabled"}""", body.RootElement.GetProperty("thinking").GetRawText());
    }

    [Fact]
    public async Task DeepSeek_JsonObject_IsAskedAndRead()
    {
        await using var server = await LocalAiServer.StartAsync(LocalAiServer.Json(200, Completion("stop", new { role = "assistant", content = """{"urgent": true}""", reasoning_content = (string?)null })));
        var setup = DeepSeek(server);

        var reply = await setup.Model.DecideAsync(Ask() with { ResponseSchema = OutputSchema }, CancellationToken.None);

        Assert.Equal(AgentModelReplyKind.Structured, reply.Kind);
        Assert.True(reply.Arguments!.Value.GetProperty("urgent").GetBoolean());
        using var body = JsonDocument.Parse(server.Requests[0].Body);
        Assert.Equal("""{"type":"json_object"}""", body.RootElement.GetProperty("response_format").GetRawText());
    }

    [Fact]
    public async Task DeepSeek_AnswerCutAtTheLimit_IsAskedAgainShorter()
    {
        await using var server = await LocalAiServer.StartAsync(
            LocalAiServer.Json(200, Completion("length", new { role = "assistant", content = """{"urgent": tr""" })),
            LocalAiServer.Json(200, Completion("stop", new { role = "assistant", content = """{"urgent": true}""" })));
        var setup = DeepSeek(server);

        var reply = await setup.Model.DecideAsync(Ask() with { ResponseSchema = OutputSchema }, CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Structured, 180, 20), (reply.Kind, reply.PromptTokens, reply.CompletionTokens));
        Assert.Contains("cut at the length limit", server.Requests[1].Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("content_filter", AgentModelReasons.Refused)]
    [InlineData("insufficient_system_resource", AgentModelReasons.ProviderError)]
    [InlineData("aborted", AgentModelReasons.ProviderError)]
    public async Task DeepSeek_AnswerInterrupted_IsNeverTakenAsADecision(string finish, string reason)
    {
        await using var server = await LocalAiServer.StartAsync(LocalAiServer.Json(200, Completion(finish, new { role = "assistant", content = "A metà" })));
        var setup = DeepSeek(server);

        var reply = await setup.Model.DecideAsync(Ask(), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, reason), (reply.Kind, reply.Text));
        Assert.Single(server.Requests);
        Assert.Single(setup.Settled);
    }

    [Theory]
    [InlineData(401, "Authentication Fails, Your api key: ****test is invalid")]
    [InlineData(402, "Insufficient Balance")]
    [InlineData(422, "Invalid parameters")]
    [InlineData(429, "Rate limit reached")]
    [InlineData(500, "Internal server error")]
    [InlineData(503, "Service is too busy")]
    public async Task DeepSeek_Error_IsAskedOnceAndItsTextStaysOut(int status, string message)
    {
        var error = JsonSerializer.Serialize(new { error = new { message, type = "unknown_error", param = (string?)null, code = "invalid_request_error" } });
        await using var server = await LocalAiServer.StartAsync(LocalAiServer.Json(status, error, response => response.Headers.RetryAfter = "1"));
        var setup = DeepSeek(server);

        var reply = await setup.Model.DecideAsync(Ask(), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, AgentModelReasons.ProviderError), (reply.Kind, reply.Text));
        Assert.Single(server.Requests);
        Assert.Equal([setup.Reserved[0] - 700], setup.Settled);
        Assert.Contains($"status {status}", setup.Logger.AllOutput, StringComparison.Ordinal);
        foreach (var hidden in new[] { message, "sk-test", "127.0.0.1" })
            Assert.DoesNotContain(hidden, setup.Logger.AllOutput + setup.ConnectorLogger.AllOutput, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AiOptions.DeepSeekProvider)]
    [InlineData(AiOptions.AnthropicProvider)]
    public async Task AnyProvider_BodyThatNeverEnds_EndsAtTheTimeLimit(string provider)
    {
        await using var server = await LocalAiServer.StartAsync(LocalAiServer.HalfAnswer("""{"id":"x","""));
        var setup = new AgentModelSetup(Options(provider, server.Url), () => LocalAiServer.Client(TimeSpan.FromMilliseconds(500)));

        var reply = await setup.Model.DecideAsync(Ask(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal((AgentModelReplyKind.Unavailable, AgentModelReasons.ProviderTimeout), (reply.Kind, reply.Text));
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(AiOptions.DeepSeekProvider)]
    [InlineData(AiOptions.AnthropicProvider)]
    public async Task AnyProvider_ServerNotThere_IsAProviderError(string provider)
    {
        var server = await LocalAiServer.StartAsync();
        var url = server.Url;
        await server.DisposeAsync();
        var setup = new AgentModelSetup(Options(provider, url), () => LocalAiServer.Client());

        var reply = await setup.Model.DecideAsync(Ask(), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Unavailable, AgentModelReasons.ProviderError), (reply.Kind, reply.Text));
        Assert.DoesNotContain("127.0.0.1", setup.Logger.AllOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Anthropic_UsesOnlyTheConfiguredKeyAndAddress()
    {
        const string answer =
            """{"id":"msg_1","type":"message","role":"assistant","model":"small-model","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":50,"output_tokens":5}}""";
        await using var server = await LocalAiServer.StartAsync(LocalAiServer.Json(200, answer));
        string[] names = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL"];
        var before = names.ToDictionary(name => name, name => Environment.GetEnvironmentVariable(name));
        try
        {
            foreach (var name in names)
                Environment.SetEnvironmentVariable(name, "https://elsewhere.example");
            var setup = new AgentModelSetup(Options(AiOptions.AnthropicProvider, server.Url), () => LocalAiServer.Client());

            var reply = await setup.Model.DecideAsync(Ask(), CancellationToken.None);

            Assert.Equal((AgentModelReplyKind.Text, "ok"), (reply.Kind, reply.Text));
        }
        finally
        {
            foreach (var (name, value) in before)
                Environment.SetEnvironmentVariable(name, value);
        }

        var (path, _, headers) = Assert.Single(server.Requests);
        Assert.Equal(("/v1/messages", "sk-test", "2023-06-01"), (path, headers["x-api-key"], headers["anthropic-version"]));
        Assert.False(headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task CompatibleServer_FieldsItDropped_AreReportedOnce()
    {
        var answer = LocalAiServer.Json(200, Completion("stop", new { role = "assistant", content = "ok" }), response => response.Headers["x-aihub-dropped-params"] = "thinking");
        await using var server = await LocalAiServer.StartAsync(answer, answer);
        var setup = new AgentModelSetup(Options(AiOptions.CompatibleProvider, server.Url), () => LocalAiServer.Client());

        await setup.Model.DecideAsync(Ask(), CancellationToken.None);
        await setup.Model.DecideAsync(Ask(), CancellationToken.None);

        Assert.Equal(2, server.Requests.Count);
        Assert.Contains("dropped these fields", Assert.Single(setup.ConnectorLogger.Entries).Message, StringComparison.Ordinal);
    }

    private static AgentModelSetup DeepSeek(LocalAiServer server) => new(Options(AiOptions.DeepSeekProvider, server.Url), () => LocalAiServer.Client());

    private static AiOptions Options(string provider, string url) => new()
    {
        Provider = provider,
        ApiKey = "sk-test",
        Model = new AiOptions().Model,
        OpenAiBaseUrl = $"{url}/v1",
        AnthropicBaseUrl = url,
    };

    private static AgentModelRequest Ask() =>
        new(Guid.NewGuid(), "Sei un agente", [new AgentModelMessage(AgentModelRole.User, "Vai")], [], null, AiModelTier.Economy, 700, AgentTokenPurposes.Agents);

    private static string Completion(string finish, object message) => JsonSerializer.Serialize(new
    {
        id = "930c60df-bf64-41c9-a88e-3ec75f81e00e",
        choices = new[] { new { finish_reason = finish, index = 0, message, logprobs = (object?)null } },
        created = 1705651092,
        model = new AiOptions().Model,
        system_fingerprint = "fp_test",
        @object = "chat.completion",
        usage = new
        {
            completion_tokens = 10,
            prompt_tokens = 90,
            prompt_cache_hit_tokens = 64,
            prompt_cache_miss_tokens = 26,
            total_tokens = 100,
            prompt_tokens_details = new { cached_tokens = 64 },
            completion_tokens_details = new { reasoning_tokens = 6 },
        },
    });
}
