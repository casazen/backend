using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Tests.Unit.Agents;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Casazen.Tests.Integration.Agents.Consumption;

/// <summary>The estimated tokens of one request, part by part, as its body leaves for the provider.</summary>
internal sealed record AiCallSize(long Instructions, long Skills, long Tools, long Mandate, long Memories, long Actions, long Results, long Output)
{
    private static readonly AiOptions Provider = new() { Provider = AiOptions.CompatibleProvider, ApiKey = "sk-test", Model = "measured", OpenAiBaseUrl = "https://ai.example/v1" };

    public long Input => Instructions + Skills + Tools + Mandate + Memories + Actions + Results;

    public static async Task<AiCallSize> OfAsync(AgentModelRequest request, AgentModelReply reply, IAgentSkillCatalog catalog)
    {
        using var body = JsonDocument.Parse(await BodyAsync(request));
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToList();
        var system = messages[0].GetProperty("content").GetString()!;
        var skills = catalog.Names.Select(name => catalog.Find(name)!.Instructions).Where(text => system.Contains(text, StringComparison.Ordinal)).Sum(text => text.Length);
        var first = messages[1].GetProperty("content").GetString()!;
        var memories = MemoriesIn(first);
        long Of(Func<string?, bool> role) => messages.Skip(2).Where(message => role(message.GetProperty("role").GetString())).Sum(message => (long)message.GetRawText().Length);
        return new AiCallSize(
            Tokens(system.Length - skills),
            Tokens(skills),
            Tokens(body.RootElement.TryGetProperty("tools", out var tools) ? tools.GetRawText().Length : 0),
            Tokens(first.Length - memories),
            Tokens(memories),
            Tokens(Of(role => role != "tool")),
            Tokens(Of(role => role == "tool")),
            Tokens((reply.ToolName?.Length ?? 0) + (reply.Arguments?.GetRawText().Length ?? 0) + (reply.Kind == AgentModelReplyKind.Text ? reply.Text?.Length ?? 0 : 0)));
    }

    // The real client writes the request for a provider that is not there: what is measured is what would have been paid.
    private static async Task<string> BodyAsync(AgentModelRequest request)
    {
        var answers = Enumerable.Repeat<Func<int, HttpResponseMessage>>(
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"role":"assistant","content":"{}"},"finish_reason":"stop"}]}""", Encoding.UTF8, "application/json"),
            }, 4);
        var paper = new AgentModelSetup(Provider, [.. answers]);
        using (AgentPromptShield.Enter(new AgentPromptShield()))
            await paper.Model.DecideAsync(request, CancellationToken.None);
        return paper.Handler.Bodies[0];
    }

    private static long Tokens(long characters) => (characters + AiTokenEstimator.CharactersPerToken - 1) / AiTokenEstimator.CharactersPerToken;

    private static int MemoriesIn(string mandate)
    {
        var start = mandate.IndexOf("\n{", StringComparison.Ordinal);
        if (start < 0)
            return 0;

        using var json = JsonDocument.Parse(mandate[(start + 1)..]);
        return json.RootElement.TryGetProperty("memories", out var memories) ? memories.GetRawText().Length : 0;
    }
}

/// <summary>What the runs of one case spend at the AI.</summary>
internal sealed record AiConsumption(string Case, IReadOnlyList<AiCallSize> Calls)
{
    public const string Heading = "caso | chiamate | ingresso | istruzioni | competenze | strumenti | mandato | ricordi | azioni | risultati | uscita | totale";

    public long Total => Calls.Sum(call => call.Input + call.Output);

    public override string ToString()
    {
        long Each(Func<AiCallSize, long> part) => Calls.Count == 0 ? 0 : Calls.Sum(part) / Calls.Count;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Case} | {Calls.Count} | {Each(call => call.Input)} | {Each(call => call.Instructions)} | {Each(call => call.Skills)} | {Each(call => call.Tools)} | {Each(call => call.Mandate)} | {Each(call => call.Memories)} | {Each(call => call.Actions)} | {Each(call => call.Results)} | {Each(call => call.Output)} | {Total}");
    }

    /// <summary>The ceiling of the case. Raising it is a choice to be made on purpose: every token more is paid by who uses the flow, at every case.</summary>
    public void StaysWithin(int calls, long tokens, ITestOutputHelper output)
    {
        output.WriteLine(Heading);
        output.WriteLine(ToString());
        Assert.True(Calls.Count <= calls, $"{Case}: {Calls.Count} calls to the AI, at most {calls} expected.\n{ToString()}");
        Assert.True(Total <= tokens, $"{Case}: {Total} tokens, at most {tokens} expected.\n{ToString()}");
    }
}

/// <summary>Stands between the engine and the model of a world, whichever it is, and measures what goes through.</summary>
internal sealed class AiMeter
{
    private readonly ConcurrentQueue<(Guid OrgId, AiCallSize Size)> _calls = new();

    public AiConsumption Of(string name, Guid orgId) => new(name, [.. _calls.Where(call => call.OrgId == orgId).Select(call => call.Size)]);

    public void Place(IWebHostBuilder builder) => builder.ConfigureTestServices(services =>
    {
        var model = services.Last(service => service.ServiceType == typeof(IAgentModel));
        services.Remove(model);
        services.AddScoped<IAgentModel>(provider => new Metered(this, Made(model, provider), provider.GetRequiredService<IAgentSkillCatalog>()));
    });

    private static IAgentModel Made(ServiceDescriptor model, IServiceProvider provider) => (IAgentModel)(
        model.ImplementationInstance ?? model.ImplementationFactory?.Invoke(provider) ?? ActivatorUtilities.CreateInstance(provider, model.ImplementationType!));

    private sealed class Metered(AiMeter meter, IAgentModel model, IAgentSkillCatalog skills) : IAgentModel
    {
        public async Task<AgentModelReply> DecideAsync(AgentModelRequest request, CancellationToken ct)
        {
            var reply = await model.DecideAsync(request, ct);
            meter._calls.Enqueue((request.OrgId, await AiCallSize.OfAsync(request, reply, skills)));
            return reply;
        }
    }
}
