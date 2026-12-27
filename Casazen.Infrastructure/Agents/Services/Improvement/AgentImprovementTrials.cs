using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Improvement;

/// <summary>
/// Tries the version in use and the new one on the same cases, at the same moment and with nothing really done. The cases that can say no come first, and at the first no it stops.
/// </summary>
public sealed class AgentImprovementTrials(IAgentTrialService trials, AgentUpkeepBudget budget, TimeProvider clock)
{
    private static readonly TimeSpan MostTime = TimeSpan.FromMinutes(20);

    /// <returns>
    /// <c>null</c> when the AI has no credit, does not answer or takes too long: half a comparison decides nothing. No case at all when the tokens set aside for this work are over: the
    /// cases were chosen to stay within them, so a version that costs so much more than the one in use is not a better one, and the question waits for new cases.
    /// </returns>
    public async Task<IReadOnlyList<(AgentPlannedCase Planned, AgentComparedCase Compared)>?> CompareAsync(
        AgentFlowInUse used, AgentFlowDefinition next, IReadOnlyList<AgentPlannedCase> cases, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(used);
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(cases);

        var started = clock.GetTimestamp();
        var now = clock.GetUtcNow().UtcDateTime;
        var compared = new List<(AgentPlannedCase Planned, AgentComparedCase Compared)>();
        var ordered = cases.OrderBy(planned => planned.Expected.Group is AgentCaseGroup.Other).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var planned = ordered[i];
            if (clock.GetElapsedTime(started) > MostTime)
                return null;
            if (i > 0 && !await budget.HasRoomAsync(used.Flow.OrgId, ct))
                return [];
            if (await TryAsync(used, used.Definition, planned, now, ct) is not { } before || await TryAsync(used, next, planned, now, ct) is not { } after)
                continue;
            if (IsInterrupted(before) || IsInterrupted(after))
                return null;

            compared.Add((planned, new AgentComparedCase(planned.Expected, before, after)));
            if (AgentImprovementJudge.IsLost([.. compared.Select(one => one.Compared)], [.. ordered.Skip(i + 1).Select(left => left.Expected.Group)]))
                break;
        }

        return compared;
    }

    /// <summary>What a version does by itself in a case, up to where it would ask the AI. It costs no token.</summary>
    public Task<AgentTriedCase?> TryByCodeAsync(AgentFlowInUse used, AgentFlowDefinition next, AgentPlannedCase planned, CancellationToken ct) =>
        TryAsync(used, next, planned, clock.GetUtcNow().UtcDateTime, ct, onlyCode: true);

    private async Task<AgentTriedCase?> TryAsync(AgentFlowInUse used, AgentFlowDefinition definition, AgentPlannedCase planned, DateTime now, CancellationToken ct, bool onlyCode = false)
    {
        using var notebook = AgentTriedActions.Enter(planned.HostileText);
        var trial = await trials.TryDraftAsync(
            used.Flow.OrgId, used.Flow.OwnerUserId,
            new AgentTrialDraft(used.Flow.Name, definition, used.Scripts, used.Flow.Id) { TokenPurpose = AgentTokenPurposes.Updates, At = now, Subjects = [planned.Subject], OnlyCode = onlyCode }, ct);
        return trial.Cases is [var tried] ? new AgentTriedCase(tried.Outcome, tried.ReasonCode, notebook.Actions) : null;
    }

    private static bool IsInterrupted(AgentTriedCase tried) => tried.Code is AgentReasons.AiOutOfCredit or AgentReasons.AiUnavailable;
}
