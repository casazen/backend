using Casazen.Core.Agents.Entities;

namespace Casazen.Core.Agents.Contracts;

/// <summary>What CasaZen did to the flows of a person while they were away, until they have read it.</summary>
public interface IAgentNotices
{
    Task<IReadOnlyList<AgentNoticeView>> ListAsync(Guid orgId, string userId, CancellationToken ct);

    /// <exception cref="Casazen.Core.Exceptions.NotFoundException">The notice is not there, or it is of somebody else.</exception>
    Task SeeAsync(Guid orgId, string userId, Guid noticeId, CancellationToken ct);
}

/// <param name="People">The names of the people the notice speaks of, by their identifier: <c>null</c> for who has none to show.</param>
public sealed record AgentNoticeView(AgentFlow Flow, AgentFlowNotice Notice, IReadOnlyDictionary<string, string?> People);

/// <summary>Tells the open pages of a person that there is something to read. It never throws: who misses it finds the notice at the next request.</summary>
public interface IAgentNoticePublisher
{
    Task PublishAsync(string userId, Guid noticeId, CancellationToken ct);
}
