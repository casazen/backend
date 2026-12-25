using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Tests;

/// <summary>
/// An agent model that gives the decisions a test wrote, one for each call and in order. It keeps the promises of the real one: a scripted call names an offered tool with
/// arguments valid for its schema, a scripted object is valid for the schema asked. A script that breaks them, or that ends too early, is a mistake of the test and raises.
/// </summary>
public sealed class ScriptedAgentModel : IAgentModel
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Lock _gate = new();

    private readonly Queue<Func<AgentModelRequest, AgentModelReply>> _script = new();

    private readonly List<AgentModelRequest> _requests = [];

    private int _calls;

    public int TokensPerCall { get; init; } = 100;

    public IReadOnlyList<AgentModelRequest> Requests
    {
        get
        {
            lock (_gate)
                return [.. _requests];
        }
    }

    public int Remaining
    {
        get
        {
            lock (_gate)
                return _script.Count;
        }
    }

    public ScriptedAgentModel Calls(string tool, object? arguments = null, string? text = null) => Decides(request =>
    {
        var descriptor = request.Tools.FirstOrDefault(item => item.Name == tool)
            ?? throw new InvalidOperationException($"The script calls {tool}, but the request offers: {string.Join(", ", request.Tools.Select(item => item.Name))}.");
        var input = ToJson(arguments ?? new { });
        Require(AgentJsonSchema.Parse(descriptor.InputSchema).Validate(input), $"The scripted arguments of {tool} are not valid");
        return Reply(AgentModelReplyKind.ToolCall, text) with { ToolName = tool, ToolCallId = $"call_{_calls}", Arguments = input };
    });

    public ScriptedAgentModel Says(string text) => Decides(_ => Reply(AgentModelReplyKind.Text, text));

    public ScriptedAgentModel Answers(object value) => Decides(request =>
    {
        if (request.ResponseSchema is null)
            throw new InvalidOperationException("The script answers with an object, but the request asks for no schema.");

        var answer = ToJson(value);
        Require(AgentJsonSchema.Parse(request.ResponseSchema).Validate(answer), "The scripted answer is not valid");
        return Reply(AgentModelReplyKind.Structured, null) with { Arguments = answer };
    });

    public ScriptedAgentModel RunsOutOfCredit() => Decides(_ => Ended(AgentModelReplyKind.OutOfCredit, AgentModelReasons.OutOfCredit, configured: true));

    public ScriptedAgentModel IsUnavailable(string reason = AgentModelReasons.ProviderError) =>
        Decides(_ => Ended(AgentModelReplyKind.Unavailable, reason, configured: reason != AgentModelReasons.NotConfigured));

    public ScriptedAgentModel Decides(Func<AgentModelRequest, AgentModelReply> decision)
    {
        lock (_gate)
            _script.Enqueue(decision);
        return this;
    }

    /// <summary>The real client refuses a purpose nobody pays for: a simulated one that accepts it would hide a function that never works.</summary>
    public static void RequireKnownPurpose(AgentModelRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!AgentTokenPurposes.IsKnown(request.Purpose))
            throw new ArgumentException($"The purpose {request.Purpose} is not one of {nameof(AgentTokenPurposes)}.", nameof(request));
    }

    public Task<AgentModelReply> DecideAsync(AgentModelRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireKnownPurpose(request);

        lock (_gate)
        {
            _requests.Add(request);
            _calls++;
            return _script.TryDequeue(out var decision)
                ? Task.FromResult(decision(request))
                : throw new InvalidOperationException($"The script has no decision for call {_calls}.");
        }
    }

    private AgentModelReply Reply(AgentModelReplyKind kind, string? text) => new(kind, text, null, null, null, TokensPerCall, 0, ProviderConfigured: true);

    private static AgentModelReply Ended(AgentModelReplyKind kind, string reason, bool configured) => new(kind, reason, null, null, null, 0, 0, configured);

    private static JsonElement ToJson(object value) => value is JsonElement element ? element : JsonSerializer.SerializeToElement(value, Json);

    private static void Require(IReadOnlyList<string> problems, string message)
    {
        if (problems.Count > 0)
            throw new InvalidOperationException($"{message}: {string.Join("; ", problems)}.");
    }
}
