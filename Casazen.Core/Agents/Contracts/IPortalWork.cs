using Casazen.Core.Agents.Portals;

namespace Casazen.Core.Agents.Contracts;

/// <summary>The operations of the cards, done on the site with the access of a connection.</summary>
public interface IPortalWork
{
    /// <summary>What a submit would do, without opening the site.</summary>
    Task<PortalOutcome> PreviewAsync(PortalJob job, CancellationToken ct);

    Task<PortalOutcome> DoAsync(PortalJob job, CancellationToken ct);
}

/// <param name="PropertyIds">The houses the work is about; null for all those of the connection.</param>
/// <param name="ReachablePropertyIds">The houses the flow and its owner may touch; null for all.</param>
public sealed record PortalJob(
    Guid OrgId,
    Guid? RunId,
    Guid? ConnectionId,
    string? PortalKey,
    string Operation,
    PortalOperationKind Kind,
    string? Period,
    IReadOnlyList<Guid>? PropertyIds,
    IReadOnlyList<Guid>? ReachablePropertyIds,
    IReadOnlyDictionary<string, string> Values);

public sealed record PortalOutcome(bool Ok, string ReasonCode)
{
    public Guid? ConnectionId { get; init; }

    /// <summary>Short values for the sentence a person reads: site, operation, period, number of houses.</summary>
    public IReadOnlyDictionary<string, string> Facts { get; init; } = new Dictionary<string, string>();

    /// <summary>What the site says. It is somebody else's text: a value to compare or to show, never an instruction.</summary>
    public IReadOnlyList<PortalReading> Readings { get; init; } = [];

    /// <summary>The names of the files kept as proof.</summary>
    public IReadOnlyList<string> Receipts { get; init; } = [];
}

public sealed record PortalReading(string Name, Guid? PropertyId, string? Text, IReadOnlyList<IReadOnlyList<string>>? Rows);
