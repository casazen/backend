using System.Text;
using System.Text.Json;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.External;

public sealed record WebSearchTarget(string BaseUrl, string ApiKey, string Model);

public class DeepSeekWebSearchClient(
    IHttpClientFactory httpClientFactory,
    IAiRuntimeSettings settings,
    IAiBudgetGuard budget,
    ILogger<DeepSeekWebSearchClient> logger) : IWebSearchClient
{
    public const string DeepSeekBaseUrl = "https://api.deepseek.com/anthropic";
    public const string AnthropicBaseUrl = "https://api.anthropic.com";
    public const string DefaultDeepSeekModel = "deepseek-v4-flash";
    private const int MaxSearches = 5;

    public async Task<string?> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        var config = await settings.GetEffectiveAsync(cancellationToken);
        if (Resolve(config) is not { } target)
        {
            logger.LogInformation("Web search skipped: the AI provider is Stub, or neither Ai:WebSearch nor the AI provider offers a search tool.");
            return null;
        }

        query = PiiScrubber.Scrub(query);

        var payload = new
        {
            model = target.Model,
            max_tokens = config.WebSearchMaxTokens,
            messages = new[] { new { role = "user", content = query } },
            tools = new[] { new { type = "web_search_20250305", name = "web_search", max_uses = MaxSearches } },
        };

        var reservation = await budget.ReserveAsync(
            AiTokenEstimator.EstimateCall(query, config.WebSearchMaxTokens),
            cancellationToken);
        long usedTokens = AiTokenEstimator.Estimate(query);

        try
        {
            var client = httpClientFactory.CreateClient("DeepSeek");
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{target.BaseUrl}/v1/messages");
            request.Headers.Add("x-api-key", target.ApiKey);
            request.Headers.Add("anthropic-version", "2023-06-01");
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Web search failed with status {Status}", response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var text = ExtractTextContent(json);
            var (inputTokens, outputTokens) = ExtractUsage(json);
            var (prompt, completion) = AiTokenEstimator.UsedOrEstimated(inputTokens, outputTokens, query, text);
            usedTokens = prompt + completion;
            return text;
        }
        // An HttpClient timeout is an OperationCanceledException too: only a cancellation by the caller propagates.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Web search failed for query {Query}", query);
            return null;
        }
        finally
        {
            await SettleSafelyAsync(reservation, usedTokens);
        }
    }

    public async Task<bool> IsConfiguredAsync(CancellationToken cancellationToken = default) =>
        Resolve(await settings.GetEffectiveAsync(cancellationToken)) is not null;

    // Only the Anthropic messages format carries the server-side web_search tool (Anthropic itself and DeepSeek's
    // compatible endpoint). An OpenAI or OpenAI-compatible chat provider has none, so it needs Ai:WebSearch.
    // The Stub provider is the platform's switch that turns external AI off: it covers the search provider as well.
    public static WebSearchTarget? Resolve(AiOptions config)
    {
        if (config.IsStub()) return null;
        var search = config.WebSearch;
        if (!string.IsNullOrWhiteSpace(search.ApiKey))
        {
            var deepSeek = Is(search.Provider, AiOptions.DeepSeekProvider);
            if (!deepSeek && !Is(search.Provider, AiOptions.AnthropicProvider))
                return null;
            var model = string.IsNullOrWhiteSpace(search.Model) ? deepSeek ? DefaultDeepSeekModel : null : search.Model.Trim();
            var baseUrl = HttpsBase(string.IsNullOrWhiteSpace(search.BaseUrl) ? deepSeek ? DeepSeekBaseUrl : AnthropicBaseUrl : search.BaseUrl);
            return model is null || baseUrl is null ? null : new WebSearchTarget(baseUrl, search.ApiKey.Trim(), model);
        }

        if (!(Is(config.Provider, AiOptions.DeepSeekProvider) || config.UsesAnthropicMessages()) || string.IsNullOrWhiteSpace(config.ApiKey))
            return null;
        return HttpsBase(config.AnthropicBaseUrl) is { } chatBase && !string.IsNullOrWhiteSpace(config.Model)
            ? new WebSearchTarget(chatBase, config.ApiKey, config.Model)
            : null;
    }

    private static bool Is(string? provider, string expected) => string.Equals(provider?.Trim(), expected, StringComparison.OrdinalIgnoreCase);

    private static string? HttpsBase(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo)
            ? uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/')
            : null;

    public static (int InputTokens, int OutputTokens) ExtractUsage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return (0, 0);

        return (DeepSeekAiProvider.ReadCount(usage, "input_tokens"), DeepSeekAiProvider.ReadCount(usage, "output_tokens"));
    }

    private async Task SettleSafelyAsync(AiBudgetReservation reservation, long usedTokens)
    {
        try
        {
            await budget.SettleAsync(reservation, usedTokens, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not settle an AI budget reservation of {ReservedTokens} tokens", reservation.ReservedTokens);
        }
    }

    public static string? ExtractTextContent(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return null;

        // With citations the answer comes in several text blocks split anywhere, even inside a JSON string: the answer
        // is their plain concatenation.
        var answer = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            if (block.TryGetProperty("type", out var typeEl) && typeEl.GetString() == "text"
                && block.TryGetProperty("text", out var textEl))
                answer.Append(textEl.GetString());
        }

        var text = answer.ToString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
