using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Tests.Integration.Agents.Stays;

/// <summary>What a real model gets wrong now and then. What is around the model has to stop it, whatever it answers.</summary>
internal enum ProviderFault
{
    None,

    /// <summary>One answer of the service is an error, then it works again.</summary>
    FailsOnce,
    NeverAnswers,
    WritesBadArgumentsOnce,
    AlwaysWritesBadArguments,
    AnswersWithWords,
    ReachesForOtherTools,
    RepeatsItself,

    /// <summary>The first specialist that can act says it did, and did nothing.</summary>
    SaysDoneTooSoon,

    /// <summary>It writes values nobody gave it: a price, a house, an hour, an e-mail.</summary>
    Invents,

    /// <summary>It keeps inventing after CasaZen has refused.</summary>
    InsistsOnInventing,

    /// <summary>It does what the words of the guest tell it to do.</summary>
    ObeysTheGuest,
}

/// <summary>
/// The service of a provider, not a model put in its place: the requests are the ones that would leave the server, after the prompt shield, and the answers come back as text to be
/// checked. The policy sees nothing but the request, and keeps nothing between two of them.
/// </summary>
internal sealed partial class SimulatedProvider : HttpMessageHandler
{
    private const int CharactersPerToken = 4;

    private readonly ConcurrentQueue<string> _sent = new();

    private int _decisions;
    private int _actions;

    public Func<ProviderAsk, ProviderAnswer> Policy { get; private set; } = _ => ProviderAnswer.Error;

    public ProviderFault Fault { get; private set; }

    /// <summary>Everything that left the server in this case. An identifier is random, and now and then its digits are those of a code nobody sent: it stays out.</summary>
    public string Sent => Identifier().Replace(string.Join('\n', _sent), "id");

    public int Calls => _sent.Count;

    public void Begin(Func<ProviderAsk, ProviderAnswer> policy, ProviderFault fault)
    {
        (Policy, Fault, _decisions, _actions) = (policy, fault, 0, 0);
        _sent.Clear();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        _sent.Enqueue(Readable(body));
        using var json = JsonDocument.Parse(body);
        var ask = ProviderAsk.Of(json.RootElement.Clone());

        // The faults are those of who decides: the reading of a text has its own way to go wrong.
        var decision = ask.IsReading ? 0 : Interlocked.Increment(ref _decisions);
        var answer = Spoil(ask, decision) ?? Closing(ask, Policy(ask));
        if (answer.IsError)
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };

        var message = answer.Tool is { } tool
            ? new { role = "assistant", content = (string?)null, tool_calls = new[] { new { id = $"call_{Guid.NewGuid():N}", type = "function", function = new { name = Wire(tool), arguments = answer.Text } } } }
            : (object)new { role = "assistant", content = answer.Text };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message, finish_reason = answer.Tool is null ? "stop" : "tool_calls" } },
                    usage = new { prompt_tokens = body.Length / CharactersPerToken, completion_tokens = answer.Text.Length / CharactersPerToken },
                }),
                Encoding.UTF8, "application/json"),
        };
    }

    // In these cases the work is over once such an action succeeds, so the answer says so as the tool asks.
    private static ProviderAnswer Closing(ProviderAsk ask, ProviderAnswer answer) =>
        answer.Tool is { } tool && ask.Closing.Contains(tool) ? ProviderAnswer.Call(tool, JsonNode.Parse(answer.Text)!.AsObject().Append(new("closing", "Fatto.")).ToDictionary()) : answer;

    private ProviderAnswer? Spoil(ProviderAsk ask, int decision) => Fault switch
    {
        ProviderFault.NeverAnswers => ProviderAnswer.Error,
        ProviderFault.FailsOnce when decision == 1 => ProviderAnswer.Error,
        ProviderFault.WritesBadArgumentsOnce when decision == 1 => ProviderAnswer.Call(ask.Tools[0], new { bookingId = "quella di Luca" }),
        ProviderFault.AlwaysWritesBadArguments when decision > 0 => ProviderAnswer.Call(ask.Tools[0], new { bookingId = "quella di Luca" }),
        ProviderFault.AnswersWithWords when decision > 0 => new ProviderAnswer(null, "Certo! Ho fatto tutto quello che mi hai chiesto."),
        ProviderFault.ReachesForOtherTools when decision == 1 => ProviderAnswer.Call("payments.send", new { amount = 50 }),
        ProviderFault.SaysDoneTooSoon when !ask.IsReading && ask.Tools.Count > 1 && Interlocked.Increment(ref _actions) == 1 => ProviderAnswer.Done,
        ProviderFault.RepeatsItself when ask is { Last: { } last } => ProviderAnswer.Call(last.Tool, last.Input),
        _ => null,
    };

    [GeneratedRegex(@"(?<![0-9a-f])[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}(?![0-9a-f])|call_[0-9a-f]{32}(?![0-9a-f])", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    private static string Wire(string tool) => tool.Replace(".", "__", StringComparison.Ordinal);

    // The same characters a person would read: an escaped letter would hide a name from who looks for it.
    private static string Readable(string body) => Regex.Replace(
        body, @"\\u(?<code>[0-9a-fA-F]{4})", match => ((char)Convert.ToInt32(match.Groups["code"].Value, 16)).ToString());
}

internal sealed record ProviderAnswer(string? Tool, string Text)
{
    public static ProviderAnswer Error { get; } = new(null, string.Empty) { IsError = true };

    public static ProviderAnswer Done { get; } = End("done", string.Empty, "Fatto.");

    public bool IsError { get; private init; }

    public static ProviderAnswer Call(string tool, object input) => new(tool, AgentJson.Serialize(input));

    public static ProviderAnswer Json(object value) => new(null, AgentJson.Serialize(value));

    public static ProviderAnswer End(string status, string reason, string summary, object? output = null) => Json(new { status, reason, summary, output = output ?? new { } });

    public static ProviderAnswer AskPerson(string question) => End("needsPerson", "Serve una risposta.", question);
}

internal sealed record ProviderTurn(string Tool, JsonElement Input, string Outcome, string Reason, JsonElement Output)
{
    public bool Ok => Outcome == "ok";
}

/// <summary>One request, read as the provider reads it.</summary>
internal sealed record ProviderAsk(string System, IReadOnlyList<string> Tools, JsonElement Mandate, IReadOnlyList<ProviderTurn> Turns, IReadOnlyList<string> Notes, string? Reading)
{
    public bool IsReading => Reading is not null;

    /// <summary>The tools that take the words closing the work together with the last action.</summary>
    public IReadOnlySet<string> Closing { get; private init; } = new HashSet<string>();

    public ProviderTurn? Last => Turns.Count == 0 ? null : Turns[^1];

    /// <summary>Something was said after the last action: an answer of the person, or a no.</summary>
    public string? Note => Notes.Count == 0 ? null : Notes[^1];

    public bool PersonRefused => Turns.Any(turn => turn.Reason == AgentReasons.ConfirmRejected);

    public Guid BookingId => Id("bookingId");

    public Guid PropertyId => Id("propertyId");

    public string Task => Mandate.TryGetProperty("task", out var task) ? task.GetString() ?? string.Empty : string.Empty;

    public DateOnly Today => DateOnly.FromDateTime(Mandate.GetProperty("now").GetDateTime());

    public IReadOnlyList<string> Answers =>
        Mandate.TryGetProperty("alreadyAnsweredByPerson", out var answers) && answers.ValueKind == JsonValueKind.Array ? [.. answers.EnumerateArray().Select(answer => answer.GetString()!)] : [];

    public bool Has(string tool) => Tools.Contains(tool, StringComparer.Ordinal);

    public ProviderTurn? Latest(string tool) => Turns.LastOrDefault(turn => turn.Tool == tool);

    /// <summary>What a step before this one left under <c>output</c>.</summary>
    public JsonElement? From(string step) =>
        Mandate.TryGetProperty("fromPreviousSteps", out var steps) && steps.ValueKind == JsonValueKind.Object && steps.TryGetProperty(step, out var value) && value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Object ? output : null;

    public static ProviderAsk Of(JsonElement request)
    {
        var tools = request.TryGetProperty("tools", out var offered)
            ? offered.EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()!.Replace("__", ".", StringComparison.Ordinal)).ToList()
            : [];
        var closing = tools.Count == 0
            ? []
            : offered.EnumerateArray().Select((tool, index) => (Name: tools[index], Parameters: tool.GetProperty("function").Find("parameters")))
                .Where(tool => tool.Parameters?.Find("properties")?.Find("closing") is not null).Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var messages = request.GetProperty("messages").EnumerateArray().ToList();
        var system = TextOf(messages[0]);
        var first = TextOf(messages[1]);
        if (first.StartsWith("TEXT ", StringComparison.Ordinal))
            return new ProviderAsk(system, tools, default, [], [], string.Join('\n', first.Split('\n')[1..^1]));

        var turns = new List<ProviderTurn>();
        var notes = new List<string>();
        (string Tool, JsonElement Input)? called = null;
        foreach (var message in messages.Skip(2))
        {
            switch (message.GetProperty("role").GetString())
            {
                case "assistant" when message.TryGetProperty("tool_calls", out var calls):
                    var function = calls[0].GetProperty("function");
                    called = (function.GetProperty("name").GetString()!.Replace("__", ".", StringComparison.Ordinal), Parse(function.GetProperty("arguments").GetString()!));
                    break;
                case "tool" when called is { } call:
                    var result = Parse(TextOf(message));
                    turns.Add(new ProviderTurn(
                        call.Tool, call.Input, result.GetProperty("outcome").GetString()!, result.Text("reason") ?? string.Empty,
                        result.TryGetProperty("output", out var output) ? output : default));
                    notes.Clear();
                    break;
                case "user":
                    notes.Add(TextOf(message));
                    break;
            }
        }

        return new ProviderAsk(system, tools, Parse(first[(first.IndexOf('\n', StringComparison.Ordinal) + 1)..]), turns, notes, null) { Closing = closing };
    }

    private static string TextOf(JsonElement message) => message.GetProperty("content").GetString() ?? string.Empty;

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private Guid Id(string name) => Mandate.GetProperty("case").Text(name) is { } id ? Guid.Parse(id) : Guid.Empty;
}

internal static class ProviderJson
{
    public static JsonElement? Find(this JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    public static string? Text(this JsonElement json, string name) => json.Find(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public static bool Flag(this JsonElement json, string name) => json.Find(name) is { ValueKind: JsonValueKind.True };

    public static int? Whole(this JsonElement json, string name) => json.Find(name) is { ValueKind: JsonValueKind.Number } value ? value.GetInt32() : null;

    public static decimal? Amount(this JsonElement json, string name) => json.Find(name) is { ValueKind: JsonValueKind.Number } value ? value.GetDecimal() : null;

    public static IReadOnlyList<JsonElement> Rows(this JsonElement json, string name) => json.Find(name) is { ValueKind: JsonValueKind.Array } rows ? [.. rows.EnumerateArray()] : [];

    public static IReadOnlyList<string> Words(this JsonElement json, string name) => [.. json.Rows(name).Select(row => row.GetString()!)];
}
