using System.Collections.Concurrent;
using System.Globalization;
using System.Resources;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services;

namespace Casazen.Tests.Integration.Agents.Automation;

/// <summary>Decides which versions of the test functions the running release has, so a test can write a flow, release and look at what happens.</summary>
public sealed class ReleaseShelf
{
    private readonly ConcurrentDictionary<(string Name, int Version), byte> _away = new();

    public ConcurrentQueue<(Guid OrgId, string Tool, int Version, JsonElement Input)> Calls { get; } = new();

    public bool Has(string name, int version) => !_away.ContainsKey((name, version));

    public void TakeAway(string name, int version) => _away[(name, version)] = 0;

    public void Release(string name, int version) => _away.TryRemove((name, version), out _);

    /// <summary>Before the release: the first version of everything, and nothing else.</summary>
    public void GoBack()
    {
        _away.Clear();
        foreach (var (name, version) in new[] { (NoteV2.Name, 2), (BookV2.Name, 2), (PowerV2.Name, 2), (MessageTool.Name, 1) })
            TakeAway(name, version);
    }
}

public sealed class ShelfCatalog(AgentToolCatalog real, ReleaseShelf shelf) : IAgentToolCatalog
{
    private const int Highest = 9;

    public IReadOnlyList<AgentToolDescriptor> All => [.. real.All.Select(tool => Find(tool.Name)?.Descriptor).OfType<AgentToolDescriptor>()];

    public IAgentTool? Find(string name, int? version = null) =>
        version is { } wanted
            ? shelf.Has(name, wanted) ? real.Find(name, wanted) : null
            : Enumerable.Range(1, Highest).Reverse().Where(number => shelf.Has(name, number)).Select(number => real.Find(name, number)).FirstOrDefault(tool => tool is not null);
}

public abstract class ReleasedTool(ReleaseShelf shelf, AgentToolDescriptor descriptor) : IAgentTool
{
    public AgentToolDescriptor Descriptor { get; } = descriptor;

    public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct)
    {
        if (!call.DryRun)
            shelf.Calls.Enqueue((call.OrgId, Descriptor.Name, Descriptor.Version, call.Input));
        decimal? amount = call.Input.TryGetProperty("amount", out var value) ? value.GetDecimal() : null;
        var request = amount is null ? null : new AgentConfirmationRequest(Descriptor.Name, amount, "EUR", new Dictionary<string, string>(), null);
        return Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "step.done", AgentJson.ToElement(new { version = Descriptor.Version }), request));
    }

    protected static AgentToolDescriptor Describe(string name, int version, string schema, AgentToolEffect effect = AgentToolEffect.ReversibleWrite) =>
        new(name, version, effect, "property.write", null, schema, AgentConfirmation.OverLimit, $"{name} {version}.");
}

public sealed class NoteV1(ReleaseShelf shelf) : ReleasedTool(
    shelf, Describe(NoteV2.Name, 1, """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"],"additionalProperties":false}"""));

public sealed class NoteV2(ReleaseShelf shelf) : ReleasedTool(
    shelf, Describe(Name, 2, """{"type":"object","properties":{"text":{"type":"string"},"colour":{"type":"string"}},"required":["text"],"additionalProperties":false}"""))
{
    public const string Name = "test.note";
}

public sealed class BookV1(ReleaseShelf shelf) : ReleasedTool(
    shelf, Describe(BookV2.Name, 1, """{"type":"object","properties":{"who":{"type":"string"},"amount":{"type":"number"}},"required":["who","amount"],"additionalProperties":false}"""));

public sealed class BookV2(ReleaseShelf shelf) : ReleasedTool(
    shelf, Describe(Name, 2, """{"type":"object","properties":{"supplier":{"type":"string"},"amount":{"type":"number"}},"required":["supplier","amount"],"additionalProperties":false}"""))
{
    public const string Name = "test.book";
}

public sealed class PowerV1(ReleaseShelf shelf) : ReleasedTool(shelf, Describe(PowerV2.Name, 1, """{"type":"object","properties":{},"additionalProperties":false}"""));

public sealed class PowerV2(ReleaseShelf shelf) : ReleasedTool(shelf, Describe(Name, 2, """{"type":"object","properties":{},"additionalProperties":false}""", AgentToolEffect.ExternalSend))
{
    public const string Name = "test.power";
}

public sealed class LetterTool(ReleaseShelf shelf) : ReleasedTool(shelf, Describe(Name, 1, Schema))
{
    public const string Name = "test.letter";

    internal const string Schema = """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"],"additionalProperties":false}""";
}

public sealed class MessageTool(ReleaseShelf shelf) : ReleasedTool(shelf, Describe(Name, 1, LetterTool.Schema))
{
    public const string Name = "test.message";
}

public sealed class ReleaseTexts() : ResourceManager("ReleaseTexts", typeof(ReleaseTexts).Assembly)
{
    public override string? GetString(string name, CultureInfo? culture) => (name, culture?.TwoLetterISOLanguageName) switch
    {
        ("AgentToolTestNote", "it") => "Scrivi una nota",
        ("AgentToolTestNote", _) => "Write a note",
        ("AgentToolNewsTestNoteV2", "it") => "Adesso puoi scegliere il colore della nota.",
        ("AgentToolNewsTestNoteV2", _) => "Now you can choose the colour of the note.",
        _ => null,
    };
}

/// <summary>What the AI writes when it is asked to adapt a flow; everything else goes to the model of the other tests.</summary>
public sealed class AdaptingModel(FakeAgentModel others) : IAgentModel
{
    private readonly ConcurrentDictionary<Guid, ConcurrentQueue<Func<Task<AgentModelReply>>>> _answers = new();

    public ConcurrentQueue<AgentModelRequest> Requests { get; } = new();

    public void WillWrite(Guid orgId, string code, Func<Task>? meanwhile = null) =>
        Add(orgId, new { certain = true, scripts = new[] { new { stepKey = "conti", code } } }, meanwhile);

    public void WillNotBeSure(Guid orgId) => Add(orgId, new { certain = false, scripts = Array.Empty<object>() }, null);

    public void WillFinish(Guid orgId) =>
        Of(orgId).Enqueue(() => Task.FromResult(new AgentModelReply(
            AgentModelReplyKind.Structured, null, null, null, AgentJson.ToElement(new { status = "done", reason = "", summary = "Fatto", output = new { } }), 100, 0, true)));

    public void WillEnd(Guid orgId, AgentModelReplyKind kind, string? reason = null) =>
        Of(orgId).Enqueue(() => Task.FromResult(new AgentModelReply(kind, reason, null, null, null, 0, 0, true)));

    public async Task<AgentModelReply> DecideAsync(AgentModelRequest request, CancellationToken ct)
    {
        if (request.Purpose != AgentTokenPurposes.Updates)
            return await others.DecideAsync(request, ct);

        Requests.Enqueue(request);
        return Of(request.OrgId).TryDequeue(out var answer) ? await answer() : throw new InvalidOperationException("The test wrote no more answers for the update.");
    }

    private void Add(Guid orgId, object answer, Func<Task>? meanwhile) => Of(orgId).Enqueue(async () =>
    {
        if (meanwhile is not null)
            await meanwhile();
        return new AgentModelReply(AgentModelReplyKind.Structured, null, null, null, AgentJson.ToElement(answer), 100, 0, true);
    });

    private ConcurrentQueue<Func<Task<AgentModelReply>>> Of(Guid orgId) => _answers.GetOrAdd(orgId, _ => new());
}

public sealed class NoticeLog : IAgentNoticePublisher
{
    public ConcurrentQueue<(string UserId, Guid NoticeId)> Sent { get; } = new();

    public Task PublishAsync(string userId, Guid noticeId, CancellationToken ct)
    {
        Sent.Enqueue((userId, noticeId));
        return Task.CompletedTask;
    }
}
