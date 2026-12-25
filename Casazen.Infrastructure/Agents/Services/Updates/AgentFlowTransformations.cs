using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Agents.Services.Updates;

public static class AgentFlowTransformationExtensions
{
    /// <summary>Registered next to the tool of the new version. The old version of the function stays registered too, until no flow uses it any more.</summary>
    public static IServiceCollection AddAgentFlowTransformation(this IServiceCollection services, IAgentFlowTransformation transformation)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(transformation);
        return services.AddSingleton(transformation);
    }
}

/// <summary>The way from the version of a function a flow uses to the one of today.</summary>
public sealed class AgentFlowTransformations
{
    private readonly ILookup<string, IAgentFlowTransformation> _known;

    public AgentFlowTransformations(IEnumerable<IAgentFlowTransformation> known)
    {
        var all = known.ToList();
        if (all.GroupBy(step => (step.Function, step.FromVersion)).FirstOrDefault(group => group.Count() > 1) is { } twice)
            throw new InvalidOperationException($"Two transformations start from {twice.Key.Function} version {twice.Key.FromVersion}.");
        if (all.FirstOrDefault(step => step.Replacement == step.Function && step.ToVersion <= step.FromVersion) is { } backwards)
            throw new InvalidOperationException($"The transformation of {backwards.Function} version {backwards.FromVersion} goes nowhere.");
        _known = all.ToLookup(step => step.Function, StringComparer.Ordinal);
    }

    public AgentFunctionPath PathOf(string function, int version, IAgentToolCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        var steps = new List<IAgentFlowTransformation>();
        var (at, atVersion, hole) = (function, version, false);

        // Every version in between that nobody transformed has to take the calls of the one before: a rename of version 3 is also for who is still at version 1.
        while (_known[at].Where(step => step.FromVersion >= atVersion).MinBy(step => step.FromVersion) is { } next && !steps.Contains(next))
        {
            hole |= next.FromVersion > atVersion
                    && !new AgentFunctionChange(at, atVersion, catalog.Find(at, atVersion)?.Descriptor, catalog.Find(at, next.FromVersion)?.Descriptor).TakesTheSameCalls;
            steps.Add(next);
            (at, atVersion) = (next.Replacement, next.ToVersion);
        }

        return new AgentFunctionPath(at, atVersion, steps, hole);
    }
}

/// <param name="HasHole">A version in the middle changed its calls and nobody said how: what comes out of the steps cannot be trusted.</param>
public sealed record AgentFunctionPath(string Function, int Version, IReadOnlyList<IAgentFlowTransformation> Steps, bool HasHole);
