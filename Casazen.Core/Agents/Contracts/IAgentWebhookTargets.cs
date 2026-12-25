using Casazen.Core.Agents.Entities;

namespace Casazen.Core.Agents.Contracts;

/// <summary>Where the flows of an organization may send data. Everybody who works on the flows sees the list; only an administrator changes it.</summary>
public interface IAgentWebhookTargets
{
    Task<IReadOnlyList<AgentWebhookTarget>> ListAsync(Guid orgId, CancellationToken ct);

    /// <summary>Adds an address, still to confirm. A step names it with its host (<see cref="AgentWebhookTargetKeys.Of"/>).</summary>
    Task<AgentWebhookTarget> AddAsync(Guid orgId, string userId, string? address, bool includesGuests, CancellationToken ct);

    /// <param name="includesGuests">The separate yes to the data of the guests: without it they are taken out of what leaves, even after the address is confirmed.</param>
    Task<AgentWebhookTarget> ConfirmAsync(Guid orgId, string userId, Guid targetId, bool includesGuests, CancellationToken ct);

    /// <summary>A new signing secret, in clear for this once. The one before stops at once.</summary>
    Task<string> NewSecretAsync(Guid orgId, string userId, Guid targetId, CancellationToken ct);

    Task RemoveAsync(Guid orgId, string userId, Guid targetId, CancellationToken ct);
}
