using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Options;
using Casazen.Core.Services;

namespace Casazen.Tests.Unit.Agents.Builder;

/// <summary>
/// The tokens of the calls of the Builder, counted on the body that would leave for the provider: the rules and the shape of the answer the platform adds are paid like the rest.
/// The ceilings are here, in one place, so that what a request costs does not grow again a sentence at a time.
/// </summary>
internal static class BuilderBill
{
    public const int MostToUnderstand = 3_000;
    public const int MostToCompose = 8_000;
    public const int MostToAct = 5_000;
    public const int MostForAProposal = 15_000;
    public const int MostForAReadyFlow = 5_000;
    public const int MostForABooking = 12_000;

    /// <summary>What is told to the model before the words of the person.</summary>
    public static async Task<long> InstructionsAsync(AgentModelRequest request) => (await ReadAsync(request)).Instructions;

    public static async Task<long> InputAsync(AgentModelRequest request)
    {
        var (instructions, words) = await ReadAsync(request);
        return instructions + words;
    }

    public static async Task<long> InputAsync(IEnumerable<AgentModelRequest> requests)
    {
        var total = 0L;
        foreach (var request in requests)
            total += await InputAsync(request);
        return total;
    }

    private static async Task<(long Instructions, long Words)> ReadAsync(AgentModelRequest request)
    {
        var provider = new AiOptions { Provider = AiOptions.CompatibleProvider, ApiKey = "sk-test", Model = "small-model", OpenAiBaseUrl = "https://ai.example/v1" };
        var setup = new AgentModelSetup(provider, _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"{}"}}]}""", Encoding.UTF8, "application/json"),
        });
        await setup.Model.DecideAsync(request with { MaxCalls = 1 }, CancellationToken.None);

        using var body = JsonDocument.Parse(setup.Handler.Bodies.Single());
        var (instructions, words) = (0L, 0L);
        foreach (var message in body.RootElement.GetProperty("messages").EnumerateArray())
        {
            var tokens = message.EnumerateObject().Where(member => member.Name != "role").Sum(member => AiTokenEstimator.Estimate(TextOf(member.Value)));
            if (message.GetProperty("role").GetString() == "system")
                instructions += tokens;
            else
                words += tokens;
        }

        return body.RootElement.TryGetProperty("tools", out var tools) ? (instructions, words + AiTokenEstimator.Estimate(tools.GetRawText())) : (instructions, words);
    }

    private static string TextOf(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
}
