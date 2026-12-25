using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Tests.Unit.Logging;
using Moq;

namespace Casazen.Tests.Unit.Agents;

internal sealed class AgentModelSetup
{
    public AgentModelSetup(AiOptions options, params Func<int, HttpResponseMessage>[] answers)
    {
        Handler = new RecordingHandler(answers);
        Model = Over(options, new AgentProviderConnector(Clients(() => new HttpClient(Handler, disposeHandler: false)), ConnectorLogger));
    }

    public AgentModelSetup(AiOptions options, Func<HttpClient> client) =>
        Model = Over(options, new AgentProviderConnector(Clients(client), ConnectorLogger));

    public AgentModelSetup(AiOptions options, IAgentProviderConnector connector) => Model = Over(options, connector);

    public AgentModel Model { get; }

    public RecordingHandler Handler { get; } = new([]);

    public Func<int, Exception?> Refusal { get; init; } = _ => null;

    public List<long> Reserved { get; } = [];

    public List<long> Settled { get; } = [];

    public List<Guid?> Payers { get; } = [];

    public RecordingLedger Ledger { get; } = new();

    public FixedDirectory Directory { get; } = new();

    public CapturingLogger<AgentModel> Logger { get; } = new();

    public CapturingLogger<AgentProviderConnector> ConnectorLogger { get; } = new();

    private AgentModel Over(AiOptions options, IAgentProviderConnector connector)
    {
        var settings = new Mock<IAiRuntimeSettings>();
        settings.Setup(s => s.GetEffectiveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(options);
        var budget = new Mock<IAiBudgetGuard>();
        budget.Setup(b => b.ReserveAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync((long tokens, CancellationToken _) =>
        {
            Reserved.Add(tokens);
            Payers.Add(AiCreditScope.Current);
            return Refusal(Reserved.Count) is { } refusal ? throw refusal : new AiBudgetReservation(Guid.NewGuid(), tokens);
        });
        budget.Setup(b => b.SettleAsync(It.IsAny<AiBudgetReservation>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback<AiBudgetReservation, long, CancellationToken>((_, used, _) => Settled.Add(used))
            .Returns(Task.CompletedTask);
        return new AgentModel(settings.Object, connector, budget.Object, Ledger, Directory, Logger);
    }

    private static IHttpClientFactory Clients(Func<HttpClient> client)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient("AiLongCall")).Returns(client);
        return factory.Object;
    }

    internal sealed class RecordingLedger : IAgentTokenLedger
    {
        public List<(Guid OrgId, string Purpose, long Tokens)> Records { get; } = [];

        public Task RecordAsync(Guid orgId, string purpose, long tokens, CancellationToken ct)
        {
            Records.Add((orgId, purpose, tokens));
            return Task.CompletedTask;
        }
    }

    internal sealed class FixedDirectory : IAgentNameDirectory
    {
        public IReadOnlyList<AgentPromptPerson> People { get; set; } = [];

        public Guid? AskedFor { get; private set; }

        public Task<IReadOnlyList<AgentPromptPerson>> FindAsync(Guid orgId, IReadOnlyCollection<string> terms, CancellationToken ct)
        {
            AskedFor = orgId;
            return Task.FromResult(People);
        }
    }

    internal sealed class RecordingHandler(Func<int, HttpResponseMessage>[] answers) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        public List<string> Urls { get; } = [];

        public List<Dictionary<string, string>> Headers { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(CancellationToken.None));
            Urls.Add(request.RequestUri!.ToString());
            Headers.Add(request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase));
            return Bodies.Count <= answers.Length
                ? answers[Bodies.Count - 1](Bodies.Count)
                : throw new InvalidOperationException($"Call {Bodies.Count} was not expected.");
        }
    }
}
