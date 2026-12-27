using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>
/// What the actions of a step do at the AI by themselves, for example to read the message of a guest. Their tokens are part of the cost of the run, though no decision of the run asked for
/// them, and an AI that did not answer is a reason to try again, not a message that cannot be understood. They stay within the limits of the run and of the day like every decision: an
/// action is not a way around them.
/// </summary>
internal sealed class AgentSpending : IDisposable
{
    private static readonly AsyncLocal<AgentSpending?> Ambient = new();

    private readonly AgentSpending? _outer = Ambient.Value;
    private readonly int? _most;
    private readonly string? _purpose;
    private readonly Func<CancellationToken, Task<bool>>? _dayHasRoom;
    private int _tokens;
    private AgentModelReply? _unanswered;
    private string? _stoppedBy;

    private AgentSpending(int? most, string? purpose, Func<CancellationToken, Task<bool>>? dayHasRoom)
    {
        (_most, _purpose, _dayHasRoom) = (most, purpose, dayHasRoom);
        Ambient.Value = this;
    }

    public static AgentModelReply? Unanswered => Ambient.Value?._unanswered;

    /// <summary>The limit that left an action of this step without the AI, if any.</summary>
    public static string? Stopped => Ambient.Value?._stoppedBy;

    /// <summary>Who pays for what the step asks: one of <see cref="AgentTokenPurposes"/>, when a step is running.</summary>
    public static string? Purpose => Ambient.Value?._purpose;

    public int Tokens => _tokens;

    public string? StoppedBy => _stoppedBy;

    public static AgentSpending Enter() => new(null, null, null);

    /// <param name="most">What the run can still spend.</param>
    /// <param name="purpose">Who pays: one of <see cref="AgentTokenPurposes"/>.</param>
    /// <param name="dayHasRoom">Whether the flow can still spend today. It is asked only when an action is about to ask the AI.</param>
    public static AgentSpending Enter(int most, string purpose, Func<CancellationToken, Task<bool>>? dayHasRoom) => new(most, purpose, dayHasRoom);

    /// <returns>The limit that forbids to ask the AI now something of this size, or <c>null</c>.</returns>
    public static async Task<string?> LimitAsync(long tokens, CancellationToken ct)
    {
        if (Ambient.Value is not { } current)
            return null;
        if (current._most is { } most && current._tokens + tokens > most)
            return current._stoppedBy = AgentReasons.TokenLimit;
        if (current._dayHasRoom is { } hasRoom && !await hasRoom(ct))
            return current._stoppedBy = AgentReasons.FlowDayLimit;
        return null;
    }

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
