namespace Casazen.Core.Agents.Contracts;

public interface IAgentWebhookSender
{
    /// <summary>One attempt, never repeated here: who calls decides when to try again, with the same <see cref="AgentWebhookMessage.Id"/>.</summary>
    Task<AgentWebhookAnswer> SendAsync(AgentWebhookMessage message, CancellationToken ct);
}

public sealed record AgentWebhookMessage(string Url, string Secret, string Id, ReadOnlyMemory<byte> Body);

public enum AgentWebhookOutcome
{
    Delivered,

    /// <summary>The service answered no: the same message would get the same answer.</summary>
    Refused,

    /// <summary>The service did not answer, or asked to try later.</summary>
    Unreachable,

    /// <summary>The address leads inside a private network, or is not one the server may contact.</summary>
    Blocked,

    /// <summary>The service sent the message to another address, which nobody confirmed.</summary>
    Redirected,
}

/// <summary>What came back. The body of the answer is never read: nothing a service writes gets into a flow from here.</summary>
public sealed record AgentWebhookAnswer(AgentWebhookOutcome Outcome, int? Status = null);
