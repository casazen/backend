using System.Text.Json;
using Anthropic;
using Anthropic.Core;
using Anthropic.Models.Messages;
using Casazen.Core.Options;
using Microsoft.Extensions.AI;

namespace Casazen.Infrastructure.Agents.External;

internal static class AnthropicConnection
{
    public static AgentProviderConnection Open(AiOptions config, HttpClient client)
    {
        var url = config.AnthropicBaseUrl.TrimEnd('/');
        // Key and token are both given, even if empty: otherwise the library looks for them in the environment and in the profile of the machine.
        var library = new AnthropicClient(new ClientOptions
        {
            HttpClient = client,
            BaseUrl = url,
            ApiKey = config.ApiKey,
            AuthToken = null,
            MaxRetries = 0,
            Timeout = client.Timeout,
        });
        return new AgentProviderConnection(library.AsIChatClient(config.Model), $"{url}|{config.Model}", client.Timeout, Variants);
    }

    // Some models refuse the switch that turns the reasoning off, some the structured output.
    private static List<ChatOptions> Variants(ChatOptions request)
    {
        var plain = request.Clone();
        plain.Tools = request.Tools?.Select(AsWritten).ToList();
        plain.ResponseFormat = null;

        var formatted = plain.Clone();
        if ((request.ResponseFormat as ChatResponseFormatJson)?.Schema is { } schema && IsClosed(schema))
            formatted.ResponseFormat = request.ResponseFormat;

        var silent = formatted.Clone();
        silent.Reasoning = new ReasoningOptions { Effort = ReasoningEffort.None };

        var quick = formatted.Clone();
        quick.RawRepresentationFactory = _ => new MessageCreateParams
        {
            MaxTokens = request.MaxOutputTokens!.Value,
            Model = request.ModelId!,
            Messages = [],
            OutputConfig = new OutputConfig { Effort = Effort.Low },
        };

        return formatted.ResponseFormat is null ? [silent, quick, plain] : [silent, quick, formatted, plain];
    }

    // The library closes every object of a schema it converts by itself: a tool that takes members with free names would be described as one that takes none.
    private static AITool AsWritten(AITool tool) => tool is not AIFunctionDeclaration declaration
        ? tool
        : ((ToolUnion)new Tool
        {
            Name = declaration.Name,
            Description = declaration.Description,
            InputSchema = new InputSchema(declaration.JsonSchema.Deserialize<Dictionary<string, JsonElement>>()!),
        }).AsAITool();

    // The structured output knows only objects whose members are all listed. With another schema the answer is asked in the instructions and checked here.
    private static bool IsClosed(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object
            || (schema.TryGetProperty("additionalProperties", out var others) && others.ValueKind != JsonValueKind.False)
            || (IsObject(schema) && !schema.TryGetProperty("properties", out _)))
            return false;

        return schema.EnumerateObject().All(keyword => keyword.Name switch
        {
            "properties" or "$defs" or "definitions" => keyword.Value.EnumerateObject().All(member => IsClosed(member.Value)),
            "items" => IsClosed(keyword.Value),
            "anyOf" or "oneOf" or "allOf" => keyword.Value.EnumerateArray().All(IsClosed),
            _ => true,
        });
    }

    private static bool IsObject(JsonElement schema) =>
        schema.TryGetProperty("type", out var type)
        && (type.ValueKind == JsonValueKind.String ? type.GetString() == "object" : type.EnumerateArray().Any(item => item.GetString() == "object"));
}
