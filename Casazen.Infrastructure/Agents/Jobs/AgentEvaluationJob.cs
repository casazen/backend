using Casazen.Infrastructure.Agents.Services.Evaluations;
using Hangfire;

namespace Casazen.Infrastructure.Agents.Jobs;

public sealed class AgentEvaluationJob(AgentEvaluationRound round)
{
    // A round costs real tokens: whatever happens it is not played again by itself.
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public Task ExecuteAsync(Guid evaluationId, CancellationToken ct) => round.PlayAsync(evaluationId, ct);
}
