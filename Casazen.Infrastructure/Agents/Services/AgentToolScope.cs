using Casazen.Core.Agents.Contracts;

namespace Casazen.Infrastructure.Agents.Services;

public sealed class AgentToolScope : IAgentToolScope
{
    public IReadOnlyList<Guid>? PropertyIds { get; set; }

    public Guid? RunId { get; set; }
}
