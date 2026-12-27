using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text;
using System.Text.Json;
using Casazen.Core.Options;
using Casazen.Infrastructure.External;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using OpenAI;
using OpenAI.Chat;
using ChatResponseFormat = OpenAI.Chat.ChatResponseFormat;

namespace Casazen.Infrastructure.Agents.External;

internal static class ChatCompletionsConnection
{
    public static AgentProviderConnection Open(AiOptions config, HttpClient client, ILogger logger)
    {
        var url = config.OpenAiBaseUrl.TrimEnd('/');
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(url),
            Transport = new Transport(client, response => DeepSeekAiProvider.ReportDroppedFields(response, url, config, logger)),
            // A second attempt would cost tokens nobody reserved.
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            NetworkTimeout = client.Timeout,
            ClientLoggingOptions = new ClientLoggingOptions { EnableLogging = false },
            EnableDistributedTracing = false,
        };
        return new AgentProviderConnection(
            new ChatClient(config.Model, new ApiKeyCredential(config.ApiKey!), options).AsIChatClient(),
            ReasoningOff.EndpointKey(config),
            client.Timeout,
            request => Variants(config, request))
        { Levels = ReasoningOff.LevelsFor(config).Length };
    }

    private static List<ChatOptions> Variants(AiOptions config, ChatOptions request)
    {
        ChatResponseFormat?[] formats = [.. Formats(config, request), null];
        return [.. from item in formats from switches in ReasoningOff.LevelsFor(config) select Variant(config, request, switches, item)];
    }

    private static ChatOptions Variant(AiOptions config, ChatOptions request, string[] switches, ChatResponseFormat? format)
    {
        var variant = request.Clone();
        variant.Temperature = 0;
        variant.ResponseFormat = null;
        variant.Tools = null;
        variant.ToolMode = null;
        variant.AllowMultipleToolCalls = null;
        variant.RawRepresentationFactory = _ => Body(config, request, switches, format);
        return variant;
    }

    private static ChatCompletionOptions Body(AiOptions config, ChatOptions request, string[] switches, ChatResponseFormat? format)
    {
        var body = new ChatCompletionOptions { ResponseFormat = format };
        // The library closes the schema of a tool that does not say if other members are welcome, and stops at a type written as a list.
        foreach (var tool in (request.Tools ?? []).OfType<AIFunctionDeclaration>())
            body.Tools.Add(ChatTool.CreateFunctionTool(tool.Name, tool.Description, BinaryData.FromString(tool.JsonSchema.GetRawText())));
        if (body.Tools.Count > 0)
        {
            body.ToolChoice = ChatToolChoice.CreateAutoChoice();
            body.AllowParallelToolCalls = Is(config, AiOptions.OpenAiProvider) ? false : null;
        }

        var members = new Dictionary<string, object?>();
        ReasoningOff.Apply(members, switches);

#pragma warning disable SCME0001 // The only way of the library to send a field it does not know.
        // The library writes the newer name of the limit, which the compatible services ignore: the answer would have none.
        body.Patch.Remove("$.max_completion_tokens"u8);
        body.Patch.Set("$.max_tokens"u8, request.MaxOutputTokens!.Value);
        foreach (var (name, value) in members)
            body.Patch.Set(Encoding.UTF8.GetBytes($"$.{name}"), JsonSerializer.SerializeToUtf8Bytes(value));
#pragma warning restore SCME0001

        return body;
    }

    // From the one that holds the answer most to the one that holds it least: a service that refuses one is sent the next.
    private static IEnumerable<ChatResponseFormat> Formats(AiOptions config, ChatOptions request)
    {
        if ((request.ResponseFormat as ChatResponseFormatJson)?.Schema is not { } schema)
            yield break;

        // An answer held to a shape cannot be the call of a function: many compatible services write the two in the same text.
        var held = Is(config, AiOptions.CompatibleProvider) && request.Tools is not { Count: > 0 } ? config.AnswerFormat : null;

        // Written here because the library would make every optional member required.
        if (Is(config, AiOptions.OpenAiProvider) || Holds(held, AiOptions.SchemaAnswers))
            yield return ChatResponseFormat.CreateJsonSchemaFormat("answer", BinaryData.FromString(schema.GetRawText()), jsonSchemaIsStrict: false);
        if (Holds(held, AiOptions.SchemaAnswers) || Holds(held, AiOptions.ObjectAnswers) || (Is(config, AiOptions.DeepSeekProvider) && request.Tools is not { Count: > 0 }))
            yield return ChatResponseFormat.CreateJsonObjectFormat();
    }

    // A setting of the server, written by hand: «Schema» is «schema».
    private static bool Holds(string? held, string way) => string.Equals(held?.Trim(), way, StringComparison.OrdinalIgnoreCase);

    private static bool Is(AiOptions config, string provider) => string.Equals(config.Provider, provider, StringComparison.OrdinalIgnoreCase);

    private sealed class Transport(HttpClient client, Action<HttpResponseMessage> received) : HttpClientPipelineTransport(client, enableLogging: false, loggerFactory: null)
    {
        protected override void OnReceivedResponse(PipelineMessage message, HttpResponseMessage httpResponse) => received(httpResponse);
    }
}
