using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.External;
using Casazen.Tests.Unit.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class DeepSeekAiProviderImagesTests
{
    private const string ChatAnswer =
        "{\"choices\":[{\"message\":{\"content\":\"{\\\"title\\\":\\\"T\\\",\\\"description\\\":\\\"D\\\"}\"}}],\"usage\":{\"prompt_tokens\":900,\"completion_tokens\":200}}";

    private const string AnthropicAnswer =
        "{\"content\":[{\"type\":\"text\",\"text\":\"risposta\"}],\"usage\":{\"input_tokens\":800,\"output_tokens\":150}}";

    private static readonly AiImage Photo = new("image/jpeg", [0xFF, 0xD8, 0xFF, 0xE0, 0x01]);

    private static AiRequest Request(int photos = 2) =>
        new("I dati dell'alloggio", Enumerable.Repeat(Photo, photos).ToList(), "Le regole", 0.6, 1200);

    [Fact]
    public async Task GenerateAsync_OpenAiCompatible_SendsTheSystemPromptAndTheImagesAsDataUrls()
    {
        var handler = new RecordingHandler(_ => Ok(ChatAnswer));
        var provider = Provider(handler);

        var result = await provider.GenerateAsync(Request(), AiModelTier.Standard, "k", Options(AiOptions.CompatibleProvider));

        Assert.Equal(2, result.ImagesRead);
        Assert.Equal(900, result.PromptTokens);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var messages = body.RootElement.GetProperty("messages");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("Le regole", messages[0].GetProperty("content").GetString());
        var parts = messages[1].GetProperty("content");
        Assert.Equal(3, parts.GetArrayLength());
        Assert.StartsWith("data:image/jpeg;base64,", parts[0].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("text", parts[2].GetProperty("type").GetString());
        Assert.Equal(0.6, body.RootElement.GetProperty("temperature").GetDouble());
        Assert.Equal(1200, body.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal("https://ai.example/v1/chat/completions", Assert.Single(handler.Urls));
    }

    [Fact]
    public async Task GenerateAsync_Anthropic_SendsImageBlocksBeforeTheText()
    {
        var handler = new RecordingHandler(_ => Ok(AnthropicAnswer));
        var provider = Provider(handler);

        var result = await provider.GenerateAsync(Request(1), AiModelTier.Standard, "k", Options(AiOptions.AnthropicProvider));

        Assert.Equal("risposta", result.Content);
        Assert.Equal(1, result.ImagesRead);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal("Le regole", body.RootElement.GetProperty("system").GetString());
        var blocks = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal("image", blocks[0].GetProperty("type").GetString());
        Assert.Equal("base64", blocks[0].GetProperty("source").GetProperty("type").GetString());
        Assert.Equal("text", blocks[1].GetProperty("type").GetString());
    }

    [Fact]
    public async Task GenerateAsync_DeepSeek_SendsTheTextAlone()
    {
        var handler = new RecordingHandler(_ => Ok(ChatAnswer));
        var provider = Provider(handler);

        var result = await provider.GenerateAsync(Request(), AiModelTier.Standard, "k", Options(AiOptions.DeepSeekProvider));

        Assert.Equal(0, result.ImagesRead);
        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal(JsonValueKind.String, body.RootElement.GetProperty("messages")[1].GetProperty("content").ValueKind);
    }

    [Theory]
    [InlineData(AiOptions.DeepSeekProvider, "deepseek-v4-flash", true)]
    [InlineData(AiOptions.DeepSeekProvider, "deepseek-chat", false)]
    [InlineData(AiOptions.OpenAiProvider, "gpt-4o", false)]
    public async Task GenerateAsync_EveryCall_OnlySendsTheThinkingToggleToSupportedDeepSeekModels(
        string providerName, string model, bool expectsToggle)
    {
        var handler = new RecordingHandler(_ => Ok(ChatAnswer));
        var options = Options(providerName);
        options.Model = model;

        await Provider(handler).GenerateAsync(Request(0), AiModelTier.Standard, "k", options);
        await Provider(handler).GenerateAsync("Un testo", AiModelTier.Standard, "k", options);

        Assert.Equal(2, handler.Bodies.Count);
        Assert.All(handler.Bodies, text =>
        {
            using var body = JsonDocument.Parse(text);
            Assert.Equal(expectsToggle, body.RootElement.TryGetProperty("thinking", out var thinking));
            if (expectsToggle)
                Assert.Equal("disabled", thinking.GetProperty("type").GetString());
            Assert.DoesNotContain("reasoning_effort", text, StringComparison.Ordinal);
            Assert.DoesNotContain("chat_template_kwargs", text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task GenerateAsync_ACompatibleServer_IsAskedForNoReasoningInEveryDialect_OnEveryCall()
    {
        var handler = new RecordingHandler(_ => Ok(ChatAnswer));
        var options = Options(AiOptions.CompatibleProvider);
        options.Model = "reasoning-model";
        options.OpenAiBaseUrl = "https://every-dialect.example/v1";

        await Provider(handler).GenerateAsync(Request(0), AiModelTier.Economy, "k", options);
        await Provider(handler).GenerateAsync("Un testo", AiModelTier.Economy, "k", options);

        Assert.Equal(2, handler.Bodies.Count);
        Assert.All(handler.Bodies, text =>
        {
            using var body = JsonDocument.Parse(text);
            var root = body.RootElement;
            Assert.Equal("none", root.GetProperty("reasoning_effort").GetString());
            Assert.False(root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
            Assert.False(root.GetProperty("enable_thinking").GetBoolean());
            Assert.Equal("disabled", root.GetProperty("thinking").GetProperty("type").GetString());
        });
    }

    [Fact]
    public async Task GenerateAsync_AServerThatRefusesTheEffort_KeepsTheOtherSwitches_AndIsNotSentTheEffortAgain()
    {
        var handler = new RecordingHandler(call => call == 1 ? Refused("unsupported value of reasoning_effort") : Ok(ChatAnswer));
        var options = Options(AiOptions.CompatibleProvider);
        options.OpenAiBaseUrl = "https://refusing-effort.example/v1";

        var first = await Provider(handler).GenerateAsync(Request(0), AiModelTier.Economy, "k", options);
        var second = await Provider(handler).GenerateAsync(Request(0), AiModelTier.Economy, "k", options);

        Assert.Equal("{\"title\":\"T\",\"description\":\"D\"}", first.Content);
        Assert.Equal(first.Content, second.Content);
        Assert.Equal(3, handler.Bodies.Count);
        Assert.Equal(["reasoning_effort", "chat_template_kwargs", "enable_thinking", "thinking"], Switches(handler.Bodies[0]));
        Assert.Equal(["chat_template_kwargs", "enable_thinking", "thinking"], Switches(handler.Bodies[1]));
        Assert.Equal(["chat_template_kwargs", "enable_thinking", "thinking"], Switches(handler.Bodies[2]));
    }

    [Fact]
    public async Task GenerateAsync_AStrictServer_GetsTheRequestWithoutAnySwitch_AndIsNotSentThemAgain()
    {
        var handler = new RecordingHandler(call => call <= 3 ? Refused("unknown member") : Ok(ChatAnswer));
        var options = Options(AiOptions.CompatibleProvider);
        options.OpenAiBaseUrl = "https://strict.example/v1";

        var first = await Provider(handler).GenerateAsync(Request(0), AiModelTier.Economy, "k", options);
        var second = await Provider(handler).GenerateAsync(Request(0), AiModelTier.Economy, "k", options);

        Assert.Equal(first.Content, second.Content);
        Assert.Equal(5, handler.Bodies.Count);
        Assert.Equal(["reasoning_effort", "chat_template_kwargs", "enable_thinking", "thinking"], Switches(handler.Bodies[0]));
        Assert.Equal(["chat_template_kwargs", "enable_thinking", "thinking"], Switches(handler.Bodies[1]));
        Assert.Equal(["chat_template_kwargs"], Switches(handler.Bodies[2]));
        Assert.Empty(Switches(handler.Bodies[3]));
        Assert.Empty(Switches(handler.Bodies[4]));
    }

    [Fact]
    public async Task GenerateAsync_ARequestRefusedForAnotherReason_StillFails_AndTheSwitchesAreKeptForTheNextCall()
    {
        var handler = new RecordingHandler(call => call <= 4 ? Refused("context too long") : Ok(ChatAnswer));
        var options = Options(AiOptions.CompatibleProvider);
        options.OpenAiBaseUrl = "https://refusing-request.example/v1";

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Provider(handler).GenerateAsync(Request(0), AiModelTier.Economy, "k", options));
        await Provider(handler).GenerateAsync(Request(0), AiModelTier.Economy, "k", options);

        Assert.Equal(5, handler.Bodies.Count);
        Assert.Equal(["reasoning_effort", "chat_template_kwargs", "enable_thinking", "thinking"], Switches(handler.Bodies[4]));
    }

    [Fact]
    public async Task GenerateAsync_FieldsTheServerDropped_AreLoggedOnce()
    {
        var handler = new RecordingHandler(_ => Ok(ChatAnswer, droppedFields: "chat_template_kwargs, reasoning_effort"));
        var logger = new CapturingLogger<DeepSeekAiProvider>();
        var options = Options(AiOptions.CompatibleProvider);
        options.OpenAiBaseUrl = "https://dropping.example/v1";

        await Provider(handler, logger).GenerateAsync(Request(0), AiModelTier.Economy, "k", options);
        await Provider(handler, logger).GenerateAsync(Request(0), AiModelTier.Economy, "k", options);

        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("chat_template_kwargs, reasoning_effort", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerateAsync_AReasoningCutByTheLimit_IsAnEmptyAnswer_NotAFailure_AndTheLogSaysWhichSwitchesWereSent()
    {
        var handler = new RecordingHandler(_ => Ok(
            "{\"choices\":[{\"message\":{\"content\":null,\"reasoning_content\":\"The guest asks\"},\"finish_reason\":\"length\"}],\"usage\":{\"prompt_tokens\":500,\"completion_tokens\":300}}"));
        var logger = new CapturingLogger<DeepSeekAiProvider>();
        var options = Options(AiOptions.CompatibleProvider);
        options.OpenAiBaseUrl = "https://cut-by-the-limit.example/v1";

        var result = await Provider(handler, logger).GenerateAsync(Request(0), AiModelTier.Economy, "k", options);

        Assert.Equal(string.Empty, result.Content);
        Assert.Equal(300, result.CompletionTokens);
        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("reasoning_effort, chat_template_kwargs, enable_thinking, thinking", warning.Message, StringComparison.Ordinal);
        Assert.Equal("length", DeepSeekAiProvider.ExtractFinishReason("{\"choices\":[{\"finish_reason\":\"length\"}]}"));
        Assert.Null(DeepSeekAiProvider.ExtractFinishReason("{\"choices\":[]}"));
    }

    [Fact]
    public async Task GenerateAsync_ImagesRefused_SendsTheTextAloneOnce()
    {
        var handler = new RecordingHandler(call => call == 1
            ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"image input not supported\"}") }
            : Ok(ChatAnswer));
        var provider = Provider(handler);

        var result = await provider.GenerateAsync(Request(), AiModelTier.Standard, "k", Options(AiOptions.CompatibleProvider));

        Assert.Equal(0, result.ImagesRead);
        Assert.Equal(2, handler.Bodies.Count);
        Assert.Contains("image_url", handler.Bodies[0]);
        Assert.DoesNotContain("image_url", handler.Bodies[1]);
    }

    [Fact]
    public async Task GenerateAsync_ServerError_IsNotRetried()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var provider = Provider(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.GenerateAsync(Request(), AiModelTier.Standard, "k", Options(AiOptions.CompatibleProvider)));
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task GenerateAsync_NoKey_AnswersUnconfiguredWithoutACall()
    {
        var handler = new RecordingHandler(_ => Ok(ChatAnswer));
        var provider = Provider(handler);
        var options = Options(AiOptions.CompatibleProvider);
        options.ApiKey = null;

        var result = await provider.GenerateAsync(Request(), AiModelTier.Standard, "k", options);

        Assert.False(result.ProviderConfigured);
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task GenerateAsync_Stub_ThroughTheSwitch_CallsNobody()
    {
        var handler = new RecordingHandler(_ => Ok(ChatAnswer));
        var switching = new SwitchingAiProvider(
            new FixedSettings(new AiOptions { Provider = AiOptions.StubProvider }),
            Provider(handler),
            new StubAiProvider(NullLogger<StubAiProvider>.Instance),
            Mock.Of<IAiBudgetGuard>(),
            NullLogger<BudgetGuardedAiProvider>.Instance);

        var result = await switching.GenerateAsync(Request(), AiModelTier.Standard, "k");

        Assert.False(result.ProviderConfigured);
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task GenerateAsync_ExternalProvider_ReservesTheImagesInTheBudget()
    {
        var handler = new RecordingHandler(_ => Ok(ChatAnswer));
        var budget = new Mock<IAiBudgetGuard>();
        long reserved = 0;
        budget.Setup(b => b.ReserveAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback<long, CancellationToken>((tokens, _) => reserved = tokens)
            .ReturnsAsync(new AiBudgetReservation(Guid.NewGuid(), 1));
        var switching = new SwitchingAiProvider(
            new FixedSettings(Options(AiOptions.CompatibleProvider)),
            Provider(handler),
            new StubAiProvider(NullLogger<StubAiProvider>.Instance),
            budget.Object,
            NullLogger<BudgetGuardedAiProvider>.Instance);

        await switching.GenerateAsync(Request(), AiModelTier.Standard, "k");

        Assert.True(reserved >= 2 * AiTokenEstimator.TokensPerImage + 1200);
        budget.Verify(b => b.SettleAsync(It.IsAny<AiBudgetReservation>(), 1100, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static AiOptions Options(string provider) => new()
    {
        Provider = provider,
        ApiKey = "sk-test",
        Model = "vision-model",
        OpenAiBaseUrl = "https://ai.example/v1",
        AnthropicBaseUrl = "https://anthropic.example",
    };

    private static DeepSeekAiProvider Provider(RecordingHandler handler, ILogger<DeepSeekAiProvider>? logger = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        return new DeepSeekAiProvider(factory.Object, Microsoft.Extensions.Options.Options.Create(new AiOptions()), logger ?? NullLogger<DeepSeekAiProvider>.Instance);
    }

    private static HttpResponseMessage Ok(string json, string? droppedFields = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (droppedFields is not null)
            response.Headers.Add(DeepSeekAiProvider.DroppedFieldsHeader, droppedFields);
        return response;
    }

    private static HttpResponseMessage Refused(string reason) =>
        new(HttpStatusCode.BadRequest) { Content = new StringContent($"{{\"error\":\"{reason}\"}}") };

    private static readonly string[] SwitchNames = ["reasoning_effort", "chat_template_kwargs", "enable_thinking", "thinking"];

    private static string[] Switches(string body)
    {
        using var document = JsonDocument.Parse(body);
        return SwitchNames
            .Where(name => document.RootElement.TryGetProperty(name, out _))
            .ToArray();
    }

    private sealed class RecordingHandler(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        public List<string> Urls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            Urls.Add(request.RequestUri!.ToString());
            return answer(Bodies.Count);
        }
    }

    private sealed class FixedSettings(AiOptions options) : IAiRuntimeSettings
    {
        public AiOptions Peek() => options;

        public Task<AiOptions> GetEffectiveAsync(CancellationToken cancellationToken = default) => Task.FromResult(options);

        public Task<AiAdminSettingsDto> GetAdminViewAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiAdminSettingsDto> UpdateAsync(UpdateAiSettingsCommand command, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
