using Casazen.Core.Agents.Contracts;
using Casazen.Core.Authorization;

namespace Casazen.Infrastructure.Agents.Tools;

/// <summary>The houses a reading may speak of: those of the person who owns the flow, and among them those of the flow.</summary>
public sealed class AgentToolReach(IAgentReachReader reaches, IAgentToolScope scope)
{
    public async Task<HouseScope> OfAsync(AgentToolCall call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);

        var reach = await reaches.ReachAsync(call.OrgId, call.UserId, ct) ?? throw new InvalidOperationException("A tool was called for somebody who no longer has access.");
        return new HouseScope(reach.Scope, scope.PropertyIds);
    }
}

public sealed record HouseScope(HostScope Host, IReadOnlyList<Guid>? PropertyIds)
{
    public bool Contains(Guid? propertyId) => PropertyIds is null || (propertyId is { } id && PropertyIds.Contains(id));

    /// <summary>The houses to ask one by one to a service that filters on a single one: a single <c>null</c> means every house.</summary>
    public IReadOnlyList<Guid?> Ask(Guid? asked) => asked is not null ? (Contains(asked) ? [asked] : []) : PropertyIds is null ? [null] : [.. PropertyIds.Select(id => (Guid?)id)];
}
