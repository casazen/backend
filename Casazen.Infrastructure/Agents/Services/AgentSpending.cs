using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// What the actions of a step do at the AI by themselves, for example to read the message of a guest. Their tokens are part of the cost of the run, though no decision of the run asked for
/// them, and an AI that did not answer is a reason to try again, not a message that cannot be understood.
/// </summary>
internal sealed class AgentSpending : IDisposable
{
    private static readonly AsyncLocal<AgentSpending?> Ambient = new();

    private readonly AgentSpending? _outer = Ambient.Value;
    private int _tokens;
    private AgentModelReply? _unanswered;

    private AgentSpending() => Ambient.Value = this;

    public static AgentModelReply? Unanswered => Ambient.Value?._unanswered;

    public int Tokens => _tokens;

    public static AgentSpending Enter() => new();

    public static void Add(AgentModelReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        Add(reply.PromptTokens + reply.CompletionTokens);
        if (Ambient.Value is { } current && reply.Kind is AgentModelReplyKind.OutOfCredit or AgentModelReplyKind.Unavailable)
            current._unanswered = reply;
    }

    /// <summary>For an action that has its own way to go on when the AI does not answer.</summary>
    public static void Add(int tokens)
    {
        if (Ambient.Value is { } current)
            Interlocked.Add(ref current._tokens, tokens);
    }

    public void Dispose() => Ambient.Value = _outer;
}
