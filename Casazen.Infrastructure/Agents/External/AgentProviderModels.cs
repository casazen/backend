using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Options;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>The names of the models a provider offers to the key of the platform. Nothing when the provider has no such list, or does not answer.</summary>
internal static partial class AgentProviderModels
{
    private const int Most = 80;

    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(15);

    public static async Task<IReadOnlyList<string>> ListAsync(AiOptions config, HttpClient client, CancellationToken ct)
    {
        if (config.UsesAnthropicMessages() || !config.IsExternalProviderActive())
            return [];

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Longest);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{config.OpenAiBaseUrl.TrimEnd('/')}/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey);
            using var response = await client.SendAsync(request, limit.Token);
            if (!response.IsSuccessStatusCode)
                return [];

            return Read(await response.Content.ReadAsStringAsync(limit.Token));
        }
        // An address or a key that cannot be written in a request are settings to correct, and not the end of who only wanted the list.
        catch (Exception failure) when (failure is HttpRequestException or OperationCanceledException or InvalidOperationException or FormatException && !ct.IsCancellationRequested)
        {
            return [];
        }
    }

    internal static IReadOnlyList<string> Read(string body)
    {
        try
        {
            using var answer = JsonDocument.Parse(body);
            if (answer.RootElement.ValueKind != JsonValueKind.Object || !answer.RootElement.TryGetProperty("data", out var models) || models.ValueKind != JsonValueKind.Array)
                return [];

            // What a provider writes ends in a log: only what looks like the name of a model.
            return
            [
                .. models.EnumerateArray()
                    .Select(model => model.ValueKind == JsonValueKind.Object && model.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null)
                    .OfType<string>().Where(name => Name().IsMatch(name)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(Most),
            ];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:/-]{0,79}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Name();
}
