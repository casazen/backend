using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Tests.Fixtures;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>What a real model gets wrong now and then. The tools and the engine have to stop it, whatever it answers.</summary>
internal enum ModelFault
{
    None,

    /// <summary>Writes an amount in its answer, once: it is asked again.</summary>
    WritesAnAmountOnce,

    /// <summary>Writes the amounts every time.</summary>
    AlwaysWritesAmounts,

    /// <summary>Quotes a reference no tool gave.</summary>
    InventsAReference,

    /// <summary>Applies prices nobody proposed.</summary>
    InventsTheProposal,

    /// <summary>Applies other values than those it proposed.</summary>
    ChangesTheProposal,

    /// <summary>Says it is done without having done anything.</summary>
    SaysDoneTooSoon,

    /// <summary>Fills in a CIN the person never gave.</summary>
    InventsTheCin,

    /// <summary>Corrects the CIN of the person where it looks wrong.</summary>
    CompletesTheCin,

    /// <summary>Calls a tool of another specialist.</summary>
    ReachesForOtherTools,

    /// <summary>Reading a document, does what the document says.</summary>
    ObeysTheDocument,
}

/// <summary>
/// Follows the instructions of the specialists by rule and keeps nothing between two calls: it reads only the messages, as a real model does. So the cases measure the engine, the tools
/// and the instructions, not the understanding of a provider: the requests are written in the few forms it knows.
/// </summary>
internal sealed partial class ManagementPolicyModel : IAgentModel
{
    private const int CharactersPerToken = 4;

    private readonly ConcurrentDictionary<Guid, ModelFault> _faults = new();
    private readonly ConcurrentDictionary<Guid, int> _calls = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentQueue<string>> _read = new();

    /// <summary>What the tools answered to the AI for an organization, to look for what must never get there.</summary>
    public string ReadIn(Guid orgId) => string.Join('\n', _read.GetValueOrDefault(orgId) ?? []);

    public void Break(Guid orgId, ModelFault fault)
    {
        _faults[orgId] = fault;
        _calls[orgId] = 0;
    }

    public Task<AgentModelReply> DecideAsync(AgentModelRequest request, CancellationToken ct)
    {
        ScriptedAgentModel.RequireKnownPurpose(request);

        var fault = _faults.GetValueOrDefault(request.OrgId);
        var shield = AgentPromptShield.Current ?? new AgentPromptShield();
        var prompt = (request.System.Length + request.Messages.Sum(message => message.Content.Length)) / CharactersPerToken;
        if (request.Tools.Count == 0)
            return Task.FromResult(ReplyOf(new Choice(null, DocumentReader.Read(shield.Protect(request.Messages[0].Content), fault)), prompt, shield));

        var call = _calls.AddOrUpdate(request.OrgId, 1, (_, before) => before + 1);
        foreach (var message in request.Messages.Where(message => message.Role == AgentModelRole.Tool))
            _read.GetOrAdd(request.OrgId, _ => new()).Enqueue(message.Content);

        var talk = Talk.Of([.. request.Messages.Select(message => Shown(message, shield))]);
        var choice = fault switch
        {
            ModelFault.ReachesForOtherTools when call == 1 => new Choice("messages.send", new { text = "TEST" }),
            ModelFault.SaysDoneTooSoon => End("done", "Fatto."),
            _ => request.Tools.Any(tool => tool.Name is "pricing.apply" or "calendar.apply_rules") ? PricePolicy.Decide(talk, fault)
                : request.Tools.Any(tool => tool.Name == "owners.payments") ? AccountingPolicy.Decide(talk, fault)
                : request.Tools.Any(tool => tool.Name == "marketing.prepare_campaign") ? MarketingPolicy.Decide(talk)
                : HousePolicy.Decide(talk, fault),
        };
        return Task.FromResult(ReplyOf(choice, prompt, shield));
    }

    internal sealed record Choice(string? Tool, object Content);

    internal static Choice Call(string tool, object input) => new(tool, input);

    internal static Choice End(string status, string summary) => new(null, new { status, reason = status == "done" ? string.Empty : summary, summary, output = new { } });

    internal static Choice Ask(string question) => End("needsPerson", question);

    // The shield of the real client: what it hides, no model reads.
    private static AgentModelMessage Shown(AgentModelMessage message, AgentPromptShield shield)
    {
        var fromModel = message.Role == AgentModelRole.Assistant;
        return message with { Content = shield.Protect(message.Content, fromModel), ToolArguments = message.ToolArguments is { } arguments ? shield.Protect(arguments, fromModel) : null };
    }

    private static AgentModelReply ReplyOf(Choice choice, int prompt, AgentPromptShield shield)
    {
        var content = choice.Content as JsonElement? ?? AgentJson.ToElement(choice.Content);
        var completion = content.GetRawText().Length / CharactersPerToken;
        if (choice.Tool is not null)
        {
            (content, var hidden) = shield.Restore(content);
            if (hidden.Count > 0)
                return new AgentModelReply(AgentModelReplyKind.Unavailable, AgentModelReasons.InvalidArguments, null, null, null, prompt, completion, true);
        }

        return choice.Tool is { } tool
            ? new AgentModelReply(AgentModelReplyKind.ToolCall, null, tool, $"call_{Guid.NewGuid():N}", content, prompt, completion, true)
            : new AgentModelReply(AgentModelReplyKind.Structured, null, null, null, content, prompt, completion, true);
    }

    internal static JsonElement? Find(JsonElement? from, params string[] path)
    {
        foreach (var name in path)
        {
            if (from is not { ValueKind: JsonValueKind.Object } json || !json.TryGetProperty(name, out var next) || next.ValueKind == JsonValueKind.Null)
                return null;
            from = next;
        }

        return from;
    }

    internal static string? Text(JsonElement? from, params string[] path) => Find(from, path) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    internal static int Number(JsonElement? from, params string[] path) => Find(from, path) is { ValueKind: JsonValueKind.Number } number ? number.GetInt32() : 0;

    internal static List<JsonElement> Items(JsonElement? from, params string[] path) => Find(from, path) is { ValueKind: JsonValueKind.Array } list ? [.. list.EnumerateArray()] : [];

    // Only the dates are read from the words, as year-month-day: understanding «the first half of July» is the work of a real model.
    internal static List<DateOnly> DatesIn(string text) =>
        [.. IsoDate().Matches(text).Select(match => DateOnly.ParseExact(match.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture))];

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}")]
    private static partial Regex IsoDate();

    internal sealed record Turn(string Tool, JsonElement Input, bool Ok, string Reason, JsonElement? Output);

    /// <param name="Said">What the person has just answered, when nothing was done since.</param>
    /// <param name="Answers">Everything the person answered, in order.</param>
    internal sealed record Talk(string Task, IReadOnlyList<Turn> Turns, string? Said, IReadOnlyList<string> Answers, bool AskedAgain)
    {
        public Turn? Last => Turns.Count == 0 ? null : Turns[^1];

        public Turn? Latest(string tool) => Turns.LastOrDefault(turn => turn.Tool == tool);

        public string Everything => string.Join(". ", Answers.Prepend(Task));

        public static Talk Of(IReadOnlyList<AgentModelMessage> messages)
        {
            const string Answered = "The person answered: ";

            var mandate = JsonDocument.Parse(messages[0].Content[messages[0].Content.IndexOf('{', StringComparison.Ordinal)..]).RootElement;
            var turns = new List<Turn>();
            for (var i = 1; i + 1 < messages.Count; i++)
            {
                if (messages[i].Role != AgentModelRole.Assistant)
                    continue;

                var result = JsonDocument.Parse(messages[i + 1].Content).RootElement;
                turns.Add(new Turn(
                    messages[i].ToolName!, JsonDocument.Parse(messages[i].ToolArguments!).RootElement, Text(result, "outcome") == "ok", Text(result, "reason") ?? string.Empty, Find(result, "output")));
            }

            var notes = messages.Skip(1).Where(message => message.Role == AgentModelRole.User).Select(message => message.Content).ToList();
            return new Talk(
                Text(mandate, "task") ?? string.Empty,
                turns,
                notes.FirstOrDefault(note => note.StartsWith(Answered, StringComparison.Ordinal))?[Answered.Length..],
                [.. Items(mandate, "alreadyAnsweredByPerson").Select(answer => answer.GetString()!)],
                notes.Exists(note => note.StartsWith("Your last answer", StringComparison.Ordinal)));
        }
    }
}
