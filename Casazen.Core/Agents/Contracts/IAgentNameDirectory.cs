using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Contracts;

public interface IAgentNameDirectory
{
    /// <summary>The guests, suppliers and owners of the org whose name shares a word with <paramref name="terms"/> (words and pairs of words of a prompt).</summary>
    Task<IReadOnlyList<AgentPromptPerson>> FindAsync(Guid orgId, IReadOnlyCollection<string> terms, CancellationToken ct);
}
