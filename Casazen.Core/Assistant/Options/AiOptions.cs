namespace Casazen.Core.Options;

public class AiOptions
{
    public const string SectionName = "Ai";

    public const string StubProvider = "Stub";

    public const string DeepSeekProvider = "DeepSeek";

    public const string OpenAiProvider = "OpenAI";

    public const string AnthropicProvider = "Anthropic";

    public const string CompatibleProvider = "OpenAiCompatible";

    public const string SchemaAnswers = "schema";

    public const string ObjectAnswers = "object";

    public string Provider { get; set; } = StubProvider;

    public string? ApiKey { get; set; }

    public string Model { get; set; } = "deepseek-v4-flash";

    /// <summary>A cheaper model of the same provider for the agents to read and sort texts with. Without it <see cref="Model"/> does that too.</summary>
    public string? LightModel { get; set; }

    /// <summary>
    /// How a compatible service is asked to hold the answers the agents give without calling a function: <see cref="SchemaAnswers"/>, <see cref="ObjectAnswers"/> or nothing.
    /// A service that refuses it is asked again without.
    /// </summary>
    public string? AnswerFormat { get; set; }

    public string AnthropicBaseUrl { get; set; } = "https://api.deepseek.com/anthropic";

    public string OpenAiBaseUrl { get; set; } = "https://api.deepseek.com";

    public int MaxCompletionTokens { get; set; } = 2048;

    public int WebSearchMaxTokens { get; set; } = 4096;

    public AiWebSearchOptions WebSearch { get; set; } = new();

    public AiSubprocessorOptions Subprocessor { get; set; } = new();

    public bool IsExternalProviderActive() =>
        !IsStub()
        && !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ChatBaseUrl());

    public bool IsStub() =>
        string.IsNullOrWhiteSpace(Provider)
        || string.Equals(Provider, StubProvider, StringComparison.OrdinalIgnoreCase);

    public bool UsesAnthropicMessages() =>
        string.Equals(Provider, AnthropicProvider, StringComparison.OrdinalIgnoreCase);

    public bool AcceptsImages() =>
        !IsStub() && !string.Equals(Provider, DeepSeekProvider, StringComparison.OrdinalIgnoreCase);

    public string ChatBaseUrl() =>
        UsesAnthropicMessages() ? AnthropicBaseUrl?.Trim() ?? string.Empty : OpenAiBaseUrl?.Trim() ?? string.Empty;
}

// A web search needs a provider with a server-side search tool (Anthropic messages format). The chat model of the
// platform may be one without it (an OpenAI-compatible gateway), so the search can use its own provider and key.
public class AiWebSearchOptions
{
    public string? Provider { get; set; }

    public string? ApiKey { get; set; }

    public string? BaseUrl { get; set; }

    public string? Model { get; set; }
}

public class AiSubprocessorOptions
{
    public string? Name { get; set; }

    public string? Purpose { get; set; }

    public string? Region { get; set; }

    /// <summary>Legal basis of a transfer outside the EEA (GDPR chapter V). To be completed by the product owner.</summary>
    public string? TransferMechanism { get; set; }

    public string? Website { get; set; }

    public string? Entity { get; set; }

    public string? Source { get; set; }
}
