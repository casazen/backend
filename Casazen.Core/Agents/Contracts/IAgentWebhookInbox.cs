namespace Casazen.Core.Agents.Contracts;

/// <summary>The calls of other programs that start a flow.</summary>
public interface IAgentWebhookInbox
{
    /// <summary>Checks the signature on the bytes as they came, then saves the declared fields and queues the work. Nothing of the body is read before the signature holds.</summary>
    Task<AgentWebhookReceipt> ReceiveAsync(string triggerKey, AgentWebhookCall call, CancellationToken ct);

    /// <summary>Starts the flow of an arrival. It is <c>false</c> while the flow is busy with the same case: the arrival has to be delivered again.</summary>
    Task<bool> DeliverAsync(Guid orgId, Guid arrivalId, CancellationToken ct);
}

public sealed record AgentWebhookCall(string? Id, string? Timestamp, string? Signature, ReadOnlyMemory<byte> Body);

public enum AgentWebhookReceipt
{
    /// <summary>Taken in charge, now or the first time the same call came.</summary>
    Accepted,

    /// <summary>The address is unknown, the key was removed, the signature is wrong or the hour is too far: the caller never learns which.</summary>
    Refused,

    NotAnObject,

    /// <summary>The work did not reach the queue: the same call, sent again, puts it there.</summary>
    TryAgain,
}

/// <summary>The address and the key of a flow that starts from outside. Who may change the flow gives and removes its key.</summary>
public interface IAgentWebhookKeys
{
    Task<AgentWebhookAddress> GetAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct);

    /// <summary>A new key, in clear for this once. The one before stops at once.</summary>
    Task<AgentWebhookKey> CreateAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct);

    Task RevokeAsync(Guid orgId, string userId, Guid flowId, CancellationToken ct);
}

public sealed record AgentWebhookAddress(string Url, bool HasKey, DateTime? LastArrivalAt);

public sealed record AgentWebhookKey(string Url, string Key);
