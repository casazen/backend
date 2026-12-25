namespace Casazen.Infrastructure.Agents.Services;

public static class AgentHouses
{
    /// <summary>The houses in both lists, where a missing list means all of them.</summary>
    public static IReadOnlyList<Guid>? Among(IReadOnlyCollection<Guid>? some, IReadOnlyCollection<Guid>? others) => (some, others) switch
    {
        (null, null) => null,
        ({ } only, null) => [.. only],
        (null, { } only) => [.. only],
        _ => [.. some.Intersect(others)],
    };
}
