using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Authorization;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>The operations of the connected sites, for the Builder: only on a site that works now, that this person reaches, and only what who connected it allowed.</summary>
public sealed class PortalStepTargets(PortalStore store, IPortalCatalog catalog, IAgentReachReader reaches, IAgentAccess access) : IAgentStepTargets
{
    public AgentStepKind Kind => AgentStepKind.Browser;

    public async Task<IReadOnlyList<AgentStepTarget>> ListAsync(Guid orgId, string userId, CancellationToken ct)
    {
        if (await reaches.ReachAsync(orgId, userId, ct) is not { } reach || !await access.CanAsync(orgId, userId, HostPermissions.AgentsRead, null, ct))
            return [];

        var maySend = await access.CanAsync(orgId, userId, HostPermissions.AgentsWrite, null, ct);
        var usable = (await store.ListAsync(orgId, ct)).Where(connection => connection.Status == PortalConnectionStatus.Connected && reach.ReachesAll(connection.PropertyIds));
        return [.. usable.SelectMany(connection => OperationsOf(connection, maySend)).DistinctBy(target => target.Target).OrderBy(target => target.Target, StringComparer.Ordinal)];
    }

    private IEnumerable<AgentStepTarget> OperationsOf(PortalConnection connection, bool maySend) =>
        catalog.Find(connection.PortalKey) is { } card && catalog.IsUsable(card)
            ? card.Operations.Where(operation => connection.AllowedOperations.Contains(operation.Key, StringComparer.Ordinal) && (maySend || operation.Kind == PortalOperationKind.Read))
                .Select(operation => new AgentStepTarget($"{card.Key}/{operation.Key}", MeaningOf(card, operation)))
            : [];

    // Both names, because the person writes in one language: the label of the connection is written by hand and could name somebody.
    private static string MeaningOf(PortalCard card, PortalOperation operation)
    {
        var does = operation.Kind == PortalOperationKind.Submit ? "sends, after a person said yes," : "reads";
        var period = operation.Period == PortalPeriodKind.None ? string.Empty : $", for the last {operation.Period.ToString().ToLowerInvariant()} that is over unless a step of its input gives \"period\"";
        var needs = operation.Inputs.Count == 0 ? string.Empty : $"; a step of its input has to give {string.Join(", ", operation.Inputs.Keys.Order(StringComparer.Ordinal))}";
        return $"{does} {BothOf(operation.Name)} on the connected site {BothOf(card.Name)}{period}{needs}";
    }

    private static string BothOf(AgentFlowText name) => name.It == name.En ? $"«{name.It}»" : $"«{name.It}» (\"{name.En}\")";
}
