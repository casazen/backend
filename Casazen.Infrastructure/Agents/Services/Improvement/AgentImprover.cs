using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Options;
using Casazen.Core.Authorization;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Improvement;

/// <summary>
/// The work of the night for one organization: writes the lessons of the finished cases, puts together the mistakes that repeat, tries a new version next to the one in use and proposes
/// it only when it is better. It never puts a version in use.
/// </summary>
public sealed class AgentImprover(
    AppDbContext db,
    AgentFlowsInUse flows,
    AgentCaseReader reader,
    AgentLessonBook lessons,
    AgentCaseBook cases,
    AgentCandidateWriter writer,
    AgentImprovementTrials trials,
    AgentLighterWork lighter,
    AgentUpkeepBudget budget,
    IAgentAccess access,
    IAgentSettingsService settings,
    AgentBell bell,
    IOptions<AgentImprovementOptions> options,
    TimeProvider clock,
    ILogger<AgentImprover> logger)
{
    private const int MaxSolvedBefore = 3;
    private const int MaxAlternatives = 5;

    public async Task ImproveAsync(Guid orgId, CancellationToken ct)
    {
        if (!(await settings.GetAsync(orgId, ct)).ImprovementsEnabled)
            return;

        await using var turn = await PostgresAdvisoryLocks.TryAcquireSessionLockAsync(db, PostgresAdvisoryLocks.Scope.AgentImprovement, orgId.ToString("N"), ct);
        if (turn is null)
            return;

        await CloseStaleAsync(orgId, ct);
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-options.Value.WindowDays);
        var found = new List<(AgentFlowInUse Used, AgentLessonGroup Group, IReadOnlyList<AgentClosedCase> Cases)>();
        var regular = new List<(AgentFlowInUse Used, IReadOnlyList<AgentClosedCase> Cases)>();
        var flowIds = await db.AgentFlows.AsNoTracking().Where(flow => flow.OrgId == orgId && flow.DeletedAt == null).OrderBy(flow => flow.Id).Select(flow => flow.Id).ToListAsync(ct);
        foreach (var flowId in flowIds)
        {
            var closed = await reader.ReadAsync(orgId, flowId, since, ct);
            await lessons.WriteAsync(orgId, flowId, closed, ct);
            var groups = await lessons.GroupsAsync(orgId, flowId, closed, ct);
            db.ChangeTracker.Clear();
            if ((groups.Count == 0 && !lighter.IsOn) || await IsBusyAsync(orgId, flowId, ct) || await flows.FindAsync(orgId, flowId, ct) is not { } used
                || !await access.CanAsync(orgId, used.Flow.OwnerUserId, HostPermissions.AgentsWrite, null, ct))
                continue;

            if (groups.Count > 0)
                found.Add((used, groups[0], closed));
            if (lighter.IsOn)
                regular.Add((used, closed));
        }

        // A mistake to put right comes before a saving. The savings ask the AI nothing: they go on when its credit is over.
        var left = await CorrectAsync(orgId, found, options.Value.MaxCandidatesPerNight, ct);

        foreach (var (used, closed) in regular)
        {
            if (left == 0)
                return;
            if (!await IsBusyAsync(orgId, used.Flow.Id, ct) && await lighter.ProposeAsync(used, closed, since, ct))
                left--;
        }
    }

    /// <returns>How many versions can still be proposed tonight.</returns>
    private async Task<int> CorrectAsync(Guid orgId, List<(AgentFlowInUse Used, AgentLessonGroup Group, IReadOnlyList<AgentClosedCase> Cases)> found, int left, CancellationToken ct)
    {
        foreach (var (used, group, closed) in found.OrderByDescending(one => one.Group.Corrections.Count > 0).ThenByDescending(one => one.Group.Lessons.Count))
        {
            if (left == 0 || !await budget.HasRoomAsync(orgId, ct))
                return left;

            var plan = await cases.PlanAsync(used.Flow, group, closed, ct);
            db.ChangeTracker.Clear();
            if (!plan.ForJudging.Any(planned => planned.Expected.Group is AgentCaseGroup.Corrected or AgentCaseGroup.Interested))
                continue;

            left--;
            if (!await TryAsync(used, group, closed, plan, ct))
                return left;
        }

        return left;
    }

    /// <returns><c>false</c> when the AI cannot go on tonight: the other flows would find the same.</returns>
    private async Task<bool> TryAsync(AgentFlowInUse used, AgentLessonGroup group, IReadOnlyList<AgentClosedCase> closed, AgentPlannedTrial plan, CancellationToken ct)
    {
        var (orgId, flowId) = (used.Flow.OrgId, used.Flow.Id);
        var suppliers = await flows.SuppliersAsync(orgId, ct);
        var writing = await writer.WriteAsync(
            new AgentWritingRequest(used, group, plan.ForWriting, suppliers, Alternatives(closed, group, suppliers), await SolvedBeforeAsync(orgId, group, ct)), ct);
        if (writing.Outcome == AgentWritingOutcome.Interrupted)
            return false;

        var results = new AgentImprovementResults
        {
            Kind = group.Kind,
            Code = group.Code,
            Tool = group.Tool,
            Hits = group.Pattern.Hits,
            Total = group.Pattern.Total,
            Weekday = group.Pattern.Weekday,
            SupplierId = group.Pattern.SupplierId,
            IsCorrection = group.Corrections.Count > 0,
            What = writing.What,
        };
        if (writing is not { Definition: { } next, What: { } what })
        {
            await SaveAsync(used, group, used.Definition.ToJson(), results with { Verdict = AgentImprovementJudge.NotFixed }, ct);
            return true;
        }

        IReadOnlyList<(AgentPlannedCase Planned, AgentComparedCase Compared)>? tried;
        try
        {
            tried = await trials.CompareAsync(used, next, plan.ForJudging, ct);
        }
        catch (DomainException ex)
        {
            logger.LogInformation("The better version of agent flow {FlowId} in org {OrgId} cannot be tried: {Code}", flowId, orgId, ex.Code);
            await SaveAsync(used, group, used.Definition.ToJson(), results with { Verdict = AgentImprovementJudge.NotFixed }, ct);
            return true;
        }

        if (tried is null)
            return false;

        var verdict = AgentImprovementJudge.Decide([.. tried.Select(one => one.Compared)]);
        logger.LogInformation("A new version of agent flow {FlowId} in org {OrgId} was tried on {Cases} cases for {Mistake}: {Verdict}", flowId, orgId, tried.Count, group.Code, verdict);
        await SaveAsync(used, group, next.ToJson(), results with { What = what, Verdict = verdict, Cases = [.. tried.Select(one => CaseOf(one.Planned.Subject, one.Compared))] }, ct);
        return true;
    }

    private async Task SaveAsync(AgentFlowInUse used, AgentLessonGroup group, string definition, AgentImprovementResults results, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var isBetter = results.Verdict == AgentImprovementJudge.Better;
        var candidate = new AgentCandidate
        {
            OrgId = used.Flow.OrgId,
            FlowId = used.Flow.Id,
            BaseVersion = used.Version.Number,
            Signature = group.Signature,
            DefinitionJson = definition,
            Summary = results.What?.En ?? string.Empty,
            ResultsJson = results.ToJson(),
            Status = isBetter ? AgentCandidateStatus.Proposed : AgentCandidateStatus.Rejected,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.ChangeTracker.Clear();
        db.AgentCandidates.Add(candidate);
        await db.SaveChangesAsync(ct);
        if (isBetter)
        {
            await bell.RingAsync(used.Flow, AgentNotificationTypes.Improvement, $"agent-improvement:{candidate.Id:N}", ct);
            return;
        }

        // The same cases would give the same answer tomorrow, and it would be paid for again: only new ones reopen the question.
        await lessons.CloseAsync(candidate.OrgId, candidate.FlowId, group.Signature, AgentLessonStatus.Dismissed, ct);
    }

    private async Task CloseStaleAsync(Guid orgId, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await db.AgentCandidates
            .Where(candidate => candidate.OrgId == orgId && candidate.Status == AgentCandidateStatus.Proposed
                                && !db.AgentFlows.Any(flow => flow.OrgId == orgId && flow.Id == candidate.FlowId && flow.DeletedAt == null && flow.ActiveVersion == candidate.BaseVersion))
            .ExecuteUpdateAsync(set => set.SetProperty(candidate => candidate.Status, AgentCandidateStatus.Stale).SetProperty(candidate => candidate.UpdatedAt, now), ct);
    }

    // One question at a time on the same flow, and none while the last yes is still under observation: two changes together would not say which one worked.
    private Task<bool> IsBusyAsync(Guid orgId, Guid flowId, CancellationToken ct) => db.AgentCandidates.AsNoTracking().AnyAsync(
        candidate => candidate.OrgId == orgId && candidate.FlowId == flowId
                     && (candidate.Status == AgentCandidateStatus.Proposed || (candidate.Status == AgentCandidateStatus.Applied && candidate.ObserveUntil != null)), ct);

    private async Task<IReadOnlyList<string>> SolvedBeforeAsync(Guid orgId, AgentLessonGroup group, CancellationToken ct)
    {
        var held = await db.AgentCandidates.AsNoTracking()
            .Where(candidate => candidate.OrgId == orgId && candidate.Status == AgentCandidateStatus.Applied && candidate.ObserveUntil == null)
            .OrderByDescending(candidate => candidate.UpdatedAt)
            .Select(candidate => candidate.ResultsJson)
            .Take(50)
            .ToListAsync(ct);
        return
        [
            .. held.Select(AgentImprovementResults.FromStored)
                .Where(results => results.Ending == AgentImprovementEndings.Confirmed && results.Code == group.Code && results.Kind == group.Kind && results.Tool == group.Tool)
                .Select(results => results.What?.En).OfType<string>().Distinct(StringComparer.Ordinal).Take(MaxSolvedBefore),
        ];
    }

    private static IReadOnlyList<Guid> Alternatives(IReadOnlyList<AgentClosedCase> closed, AgentLessonGroup group, IReadOnlyDictionary<Guid, string> suppliers)
    {
        var requests = closed.SelectMany(one => one.Requests).Where(request => suppliers.ContainsKey(request.SupplierId)).ToList();
        var refused = requests.Where(request => request.End != AgentRequestEnd.Fine).GroupBy(request => request.SupplierId).ToDictionary(same => same.Key, same => same.Count());
        return
        [
            .. requests.Where(request => request is { IsDone: true, End: AgentRequestEnd.Fine } && request.SupplierId != group.Pattern.SupplierId)
                .GroupBy(request => request.SupplierId)
                .Where(same => same.Count() > refused.GetValueOrDefault(same.Key))
                .OrderByDescending(same => same.Count()).ThenBy(same => same.Key)
                .Select(same => same.Key).Take(MaxAlternatives),
        ];
    }

    private static AgentImprovementCase CaseOf(AgentSubject subject, AgentComparedCase compared) => new(
        compared.Expected.Group, subject.Type, subject.Id, subject.PropertyId, subject.BookingId, compared.WasRight, compared.IsRight, compared.Before.Code, compared.After.Code);
}
