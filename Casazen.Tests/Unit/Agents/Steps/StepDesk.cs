using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Steps;
using Microsoft.Extensions.Options;
using Moq;

namespace Casazen.Tests.Unit.Agents.Steps;

/// <summary>One agent step on its own: the real functions of the catalog described as they are, with the answers the test gives them, and an AI that says what it is told to.</summary>
internal sealed class StepDesk : IAgentToolCatalog, IAgentToolRunner, IAgentModel, IAgentSkillCatalog, IAgentMemory
{
    public static readonly Guid BookingId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    public static readonly Guid PropertyId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private static readonly AgentFlowTemplates Templates = new([new ReceiptsAndSubmissions()]);

    private readonly Dictionary<string, Queue<AgentToolResult>> _results = new(StringComparer.Ordinal);
    private readonly Queue<AgentModelReply> _replies = new();
    private readonly AgentStepExecutor _executor;

    public StepDesk() => _executor = new AgentStepExecutor([this], this, this, this, Subjects(), Options.Create(new AgentEngineOptions()), this);

    public List<(string Tool, JsonElement Input)> Done { get; } = [];

    public List<AgentToolCall> Calls { get; } = [];

    public List<AgentModelRequest> Asked { get; } = [];

    public List<AgentRecalledMemory> Memories { get; } = [];

    public AgentStepMemory Memory { get; } = new();

    public Dictionary<string, JsonElement> Before { get; } = new(StringComparer.Ordinal);

    public required AgentFlowDefinition Flow { get; init; }

    public required AgentFlowStep Step { get; init; }

    public AgentSubject Subject { get; init; } = new(AgentSubjectTypes.Booking, BookingId, PropertyId, BookingId);

    public int TokensLeft { get; set; } = 60_000;

    public DateTime Now { get; set; } = new(2026, 12, 25, 10, 7, 31, DateTimeKind.Utc);

    public DateTime? Deadline { get; set; }

    public IReadOnlyList<string> Actions => [.. Done.Select(done => done.Tool)];

    /// <param name="message">The task a person wrote in the place of the ready one.</param>
    public static StepDesk Of(string flow, string step, string? message = null, string language = "it")
    {
        var definition = Templates.DefinitionOf(flow, language, null)!;
        var found = definition.Steps.Single(one => one.Key == step);
        return new StepDesk { Flow = definition, Step = message is null ? found : found with { Message = message } };
    }

    public StepDesk Answers(string tool, object? output, string reason = "ok", AgentStepOutcome outcome = AgentStepOutcome.Ok)
    {
        if (!_results.TryGetValue(tool, out var queue))
            _results[tool] = queue = new Queue<AgentToolResult>();
        queue.Enqueue(new AgentToolResult(outcome, reason, output is null ? null : AgentJson.ToElement(output)));
        return this;
    }

    public StepDesk AiCalls(string tool, object input)
    {
        _replies.Enqueue(new AgentModelReply(AgentModelReplyKind.ToolCall, null, tool, null, AgentJson.ToElement(input), 100, 10, ProviderConfigured: true));
        return this;
    }

    public StepDesk AiEnds(string status = "done", string summary = "Fatto.")
    {
        _replies.Enqueue(new AgentModelReply(AgentModelReplyKind.Structured, null, null, null, AgentJson.ToElement(new { status, summary }), 100, 10, ProviderConfigured: true));
        return this;
    }

    /// <summary>Goes on as the engine does, until the step ends or waits.</summary>
    public async Task<AgentStepResult> RunAsync(AgentStepAnswer? answer = null)
    {
        for (var turn = 0; turn < 40; turn++)
        {
            var result = await _executor.ExecuteAsync(Context(answer), CancellationToken.None);
            answer = null;
            TokensLeft -= result.Tokens;
            if (result.Progress is not (AgentStepProgress.Decided or AgentStepProgress.Again))
                return result;
        }

        throw new InvalidOperationException("The step goes round in circles.");
    }

    public Task<AgentStepResult> PersonSaysAsync(string text) =>
        RunAsync(new AgentStepAnswer(AgentWaitKind.Reply, AgentReasons.AiAsksPerson, AgentAnswerOptions.Approve, AgentJson.ToElement(text), "user"));

    public AgentStepContext Context(AgentStepAnswer? answer = null) => new(
        Guid.Parse("33333333-3333-4333-8333-333333333333"), Guid.Parse("44444444-4444-4444-8444-444444444444"), Guid.NewGuid(), Guid.NewGuid(), "Prova", Flow, Step, Subject, "user", 1, "key",
        new AgentExecutionLimits(40, 60_000, null, "EUR", AgentAutonomy.WithinLimits, Step.Tools, null), Before, Memory, answer, Now, Deadline ?? Now.Date.AddDays(3), TokensLeft, 20, DryRun: false);

    IReadOnlyList<AgentToolDescriptor> IAgentToolCatalog.All => AgentParts.Tools;

    IAgentTool? IAgentToolCatalog.Find(string name, int? version) =>
        AgentParts.Tools.Where(tool => tool.Name == name && (version is null || tool.Version == version)).MaxBy(tool => tool.Version) is { } found ? new Described(found) : null;

    Task<AgentToolResult> IAgentToolRunner.RunAsync(string tool, AgentToolCall call, AgentExecutionLimits limits, CancellationToken ct)
    {
        Done.Add((tool, call.Input));
        Calls.Add(call);
        return Task.FromResult(_results.TryGetValue(tool, out var queue) && queue.Count > 0
            ? queue.Count > 1 ? queue.Dequeue() : queue.Peek()
            : throw new InvalidOperationException($"Nobody said what {tool} answers."));
    }

    Task<AgentModelReply> IAgentModel.DecideAsync(AgentModelRequest request, CancellationToken ct)
    {
        Asked.Add(request);
        return Task.FromResult(_replies.Count > 0 ? _replies.Dequeue() : throw new InvalidOperationException("The AI was asked and nobody said what it answers."));
    }

    IReadOnlyCollection<string> IAgentSkillCatalog.Names => [.. AgentParts.Skills.Select(skill => skill.Name)];

    AgentSkill? IAgentSkillCatalog.Find(string name) => AgentParts.Skills.FirstOrDefault(skill => skill.Name == name);

    Task<IReadOnlyList<AgentRecalledMemory>> IAgentMemory.RecallAsync(Guid orgId, AgentMemoryQuery query, CancellationToken ct) => Task.FromResult<IReadOnlyList<AgentRecalledMemory>>(Memories);

    Task<AgentMemoryView> IAgentMemory.RememberAsync(Guid orgId, string userId, AgentMemoryDraft draft, CancellationToken ct) => throw new NotSupportedException();

    Task<Guid?> IAgentMemory.ProposeAsync(Guid orgId, AgentMemoryObservation observation, CancellationToken ct) => throw new NotSupportedException();

    Task<AgentMemoryView> IAgentMemory.ConfirmAsync(Guid orgId, string userId, Guid id, CancellationToken ct) => throw new NotSupportedException();

    Task IAgentMemory.RejectAsync(Guid orgId, string userId, Guid id, CancellationToken ct) => throw new NotSupportedException();

    Task<IReadOnlyList<AgentMemoryView>> IAgentMemory.ListAsync(Guid orgId, string userId, AgentMemoryFilter filter, CancellationToken ct) => throw new NotSupportedException();

    Task<AgentMemoryView> IAgentMemory.ChangeAsync(Guid orgId, string userId, Guid id, AgentMemoryChange change, CancellationToken ct) => throw new NotSupportedException();

    Task IAgentMemory.DeleteAsync(Guid orgId, string userId, Guid id, CancellationToken ct) => throw new NotSupportedException();

    private static IAgentSubjects Subjects()
    {
        var subjects = new Mock<IAgentSubjects>();
        subjects.Setup(known => known.PeopleAsync(It.IsAny<Guid>(), It.IsAny<AgentSubject>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        return subjects.Object;
    }

    private sealed record Described(AgentToolDescriptor Descriptor) : IAgentTool
    {
        public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct) => throw new NotSupportedException();
    }
}
