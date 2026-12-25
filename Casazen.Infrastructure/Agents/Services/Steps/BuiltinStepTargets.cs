using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;

namespace Casazen.Infrastructure.Agents.Services.Steps;

public sealed class BuiltinStepTargets(IEnumerable<IAgentBuiltinWork> works) : IAgentStepTargets
{
    public AgentStepKind Kind => AgentStepKind.Builtin;

    public Task<IReadOnlyList<AgentStepTarget>> ListAsync(Guid orgId, string userId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AgentStepTarget>>([.. works.OrderBy(work => work.Target, StringComparer.Ordinal).Select(work => new AgentStepTarget(work.Target, work.Meaning))]);
}
