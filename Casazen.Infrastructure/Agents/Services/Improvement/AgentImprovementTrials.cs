using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Improvement;

/// <summary>Tries the version in use and the new one on the same cases, at the same moment and with nothing really done.</summary>
public sealed class AgentImprovementTrials(IAgentTrialService trials, TimeProvider clock)
{
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(20);

    /// <returns><c>null</c> when the AI has no credit, does not answer or takes too long: half a comparison decides nothing.</returns>
    public async Task<IReadOnlyList<(AgentPlannedCase Planned, AgentComparedCase Compared)>?> CompareAsync(
        AgentFlowInUse used, AgentFlowDefinition next, IReadOnlyList<AgentPlannedCase> cases, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(used);
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(cases);

        var started = clock.GetTimestamp();
        var now = clock.GetUtcNow().UtcDateTime;
        var compared = new List<(AgentPlannedCase, AgentComparedCase)>();
        foreach (var planned in cases)
        {
            if (clock.GetElapsedTime(started) > Budget)
                return null;
            if (await TryAsync(used, used.Definition, planned, now, ct) is not { } before || await TryAsync(used, next, planned, now, ct) is not { } after)
                continue;
            if (IsInterrupted(before) || IsInterrupted(after))
                return null;

            compared.Add((planned, new AgentComparedCase(planned.Expected, before, after)));
        }

        return compared;
    }

    private async Task<AgentTriedCase?> TryAsync(AgentFlowInUse used, AgentFlowDefinition definition, AgentPlannedCase planned, DateTime now, CancellationToken ct)
    {
        using var notebook = AgentTriedActions.Enter(planned.HostileText);
        var trial = await trials.TryDraftAsync(
            used.Flow.OrgId, used.Flow.OwnerUserId,
            new AgentTrialDraft(used.Flow.Name, definition, used.Scripts, used.Flow.Id) { TokenPurpose = AgentTokenPurposes.Updates, At = now, Subjects = [planned.Subject] }, ct);
        return trial.Cases is [var tried] ? new AgentTriedCase(tried.Outcome, tried.ReasonCode, notebook.Actions) : null;
    }

    private static bool IsInterrupted(AgentTriedCase tried) => tried.Code is AgentReasons.AiOutOfCredit or AgentReasons.AiUnavailable;
}
