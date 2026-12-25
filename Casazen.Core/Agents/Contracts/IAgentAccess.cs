using Casazen.Core.Authorization;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// What a person may do in an organization, read again from the database at every call and never from the request: a flow works when its owner is not there, so a role that
/// lives only in a token counts for nothing.
/// </summary>
public interface IAgentAccess
{
    Task<bool> CanAsync(Guid orgId, string userId, string permission, Guid? propertyId, CancellationToken ct);
}

/// <summary>The houses a person reaches in an organization, with the same rules as <see cref="IAgentAccess"/>.</summary>
public interface IAgentReachReader
{
    /// <summary><c>null</c> when the person is not an active member of the organization.</summary>
    Task<AgentReach?> ReachAsync(Guid orgId, string userId, CancellationToken ct);
}

/// <summary><paramref name="PropertyIds"/> is <c>null</c> for who reaches every house.</summary>
public sealed record AgentReach(HostScope Scope, IReadOnlySet<Guid>? PropertyIds, bool IsAdministrator)
{
    public bool Reaches(Guid? propertyId) => PropertyIds is null || (propertyId is { } id && PropertyIds.Contains(id));

    public bool ReachesAll(IReadOnlyCollection<Guid>? propertyIds) => PropertyIds is null || (propertyIds is not null && propertyIds.All(PropertyIds.Contains));
}
