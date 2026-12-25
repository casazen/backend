using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Improvement;

/// <param name="Cases">The cases it was written from.</param>
public sealed record AgentFoundWay(string Signature, AgentFlowDefinition Next, AgentTokenSaving Saving, IReadOnlyList<AgentWaySource> Cases);

/// <param name="Code">How the case ended.</param>
/// <param name="Writes">What the version in use did in it, by function and fingerprint.</param>
public sealed record AgentWaySource(AgentSubject Subject, string Code, IReadOnlySet<(string Tool, string Hash)> Writes);

/// <summary>
/// Looks for a step the AI always does in the same way, in what the finished cases kept of it: every action with its input and its answer, as long as nobody asked to forget the guest.
/// What the AI thought is not kept, so a decision that leaves no trace in the actions is not found here: the ways written from them give up at the first thing never seen.
/// </summary>
public sealed class AgentWayFinder(AppDbContext db, IAgentToolCatalog catalog, IAgentMemory recall, AgentStepWays ways)
{
    private const int MostCases = 40;

    // Less than this is not worth a question to a person.
    private const double LeastSaving = 0.15;

    public async Task<AgentFoundWay?> FindAsync(AgentFlowInUse used, IReadOnlyList<AgentClosedCase> closed, DateTime since, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(used);
        ArgumentNullException.ThrowIfNull(closed);

        var asked = await AskedAsync(used.Flow, since, ct);
        var steps = used.Definition.Steps.Where(step => step.Kind == AgentStepKind.Agent)
            .Select(step => (Step: step, Fit: ways.FitOf(used.Definition, step)))
            .Where(one => one.Step.Way?.Fit != one.Fit && !asked.Contains((one.Step.Key, one.Fit)))
            .ToList();
        if (steps.Count == 0 || closed.Select(one => one.Run.SubjectId).Distinct().Count() < AgentWayLearner.MinCases)
            return null;

        var runs = await RunsAsync(used.Flow.OrgId, closed, ct);
        var definitions = await DefinitionsAsync(used.Flow.OrgId, runs, ct);
        var ends = closed.ToDictionary(one => one.Run.Id);
        var found = new List<StepWay>();
        foreach (var (step, fit) in steps)
        {
            var known = runs.Where(run => definitions.GetValueOrDefault(run.FlowVersionId) is { } then && then.Find(step.Key) is { Kind: AgentStepKind.Agent } old && ways.FitOf(then, old) == fit).ToList();
            if (await FindInAsync(used, step, fit, known, ends, ct) is { } way)
                found.Add(way);
        }

        if (found.Count == 0)
            return null;

        var cases = found.SelectMany(one => one.Runs).DistinctBy(run => run.Id).ToList();
        var before = cases.Average(run => run.TokensUsed);
        var saved = found.Sum(one => one.Saved);
        if (saved < before * LeastSaving)
            return null;

        var next = used.Definition with { Steps = [.. used.Definition.Steps.Select(step => found.Find(one => one.StepKey == step.Key) is { } one ? step with { Way = one.Way } : step)] };
        return AgentWayGuard.Problems(used.Definition, next).Count > 0
            ? null
            : new AgentFoundWay(
                AgentJson.Fingerprint("way", AgentJson.ToElement(found.Select(one => new { one.StepKey, one.Way.Fit }))),
                next,
                new AgentTokenSaving(
                    [.. found.Select(one => one.StepKey)], found.Exists(one => one.Way.Ends), (int)Math.Round(before), (int)Math.Round(Math.Max(before - saved, 0)), found.Min(one => one.Recognized), cases.Count),
                [.. cases.Select(run => new AgentWaySource(new AgentSubject(run.SubjectType, run.SubjectId, run.PropertyId, run.BookingId), run.StatusCode ?? AgentReasons.Done, WritesOf(run)))]);
    }

    private async Task<StepWay?> FindInAsync(AgentFlowInUse used, AgentFlowStep step, string fit, List<AgentRun> runs, Dictionary<Guid, AgentClosedCase> closed, CancellationToken ct)
    {
        var (good, wrong) = (new List<(AgentRun Run, AgentWorkCase Work, bool SaidItWasOver)>(), new List<AgentWorkCase>());
        foreach (var run in runs)
        {
            if (AgentJson.Read<AgentRunState>(run.StateJson) is not { } state || !state.Steps.TryGetValue(step.Key, out var progress) || progress.Memory.Turns.Count == 0)
                continue;
            if (await MemoriesThenAsync(used, step, run, ct) is not { } memories)
                continue;

            var work = AgentStepWays.WorkOf(
                used.Definition, step, new AgentSubject(run.SubjectType, run.SubjectId, run.PropertyId, run.BookingId), progress.Memory, run.StartedAt, run.Deadline, memories,
                await AgentWebhookInbox.OutputsAsync(db, run, state, ct));
            if (WentWell(run, closed[run.Id], progress))
                good.Add((run, work with { IsWhole = true }, progress.State == AgentStepState.Done && run.AiDecisions > state.Steps.Values.Sum(one => one.Memory.Turns.Count(turn => !turn.ByCode))));
            else
                wrong.Add(work);
        }

        good = [.. good.DistinctBy(one => one.Run.SubjectId)];
        if (AgentWayLearner.Learn([.. good.Select(one => one.Work)], wrong, IsRead, AgentClosing.IsPossible(used.Definition, step.Key)) is not { } learned)
            return null;

        var calls = await CallsAsync(used.Flow.OrgId, [.. good.Select(one => one.Run.Id)], ct);
        var isOnlyAgent = used.Definition.Steps.Count(one => one.Kind == AgentStepKind.Agent) == 1;
        var saved = good.Select((one, i) => learned.Recognized[i] ? SavedBy(learned.Way, one.Run, one.Work, one.SaidItWasOver, [.. calls[one.Run.Id]], isOnlyAgent) : 0).Average();
        return saved <= 0 ? null : new StepWay(step.Key, learned.Way with { Fit = fit }, saved, learned.Recognized.Count(same => same), [.. good.Select(one => one.Run)]);
    }

    // A no, or a version that went back, is an answer for as long as the same cases would ask the same question.
    private async Task<HashSet<(string StepKey, string Fit)>> AskedAsync(AgentFlow flow, DateTime since, CancellationToken ct)
    {
        var tried = await db.AgentCandidates.AsNoTracking()
            .Where(candidate => candidate.OrgId == flow.OrgId && candidate.FlowId == flow.Id && candidate.Status != AgentCandidateStatus.Stale && candidate.CreatedAt >= since)
            .Select(candidate => new { candidate.DefinitionJson, candidate.ResultsJson }).ToListAsync(ct);
        return
        [
            .. tried.Where(candidate => AgentImprovementResults.FromStored(candidate.ResultsJson).Saving is not null)
                .SelectMany(candidate => AgentFlowDefinition.FromStored(candidate.DefinitionJson)?.Steps ?? [])
                .Where(step => step.Way is not null).Select(step => (step.Key, step.Way!.Fit)),
        ];
    }

    private HashSet<(string Tool, string Hash)> WritesOf(AgentRun run) =>
    [
        .. (AgentJson.Read<AgentRunState>(run.StateJson)?.Steps.Values ?? Enumerable.Empty<AgentStepProgressState>()).SelectMany(step => step.Memory.Turns)
            .Where(turn => !IsRead(turn.Tool))
            .Select(turn => (turn.Tool, catalog.Find(turn.Tool)?.Descriptor is { } tool ? AgentToolInput.Fingerprint(tool, turn.Arguments) : string.Empty)),
    ];

    /// <summary>The answers of the AI nobody would have asked for. Each one is counted by itself where it can be; otherwise all the answers of the case weigh the same.</summary>
    private static double SavedBy(AgentStepWay way, AgentRun run, AgentWorkCase work, bool saidItWasOver, IReadOnlyList<int> calls, bool isOnlyAgent)
    {
        var asked = work.Turns.Take(way.Moves.Count).Count(turn => !turn.ByCode);
        if (way.Ends)
            asked = isOnlyAgent ? run.AiDecisions : saidItWasOver ? asked + 1 : asked;
        asked = Math.Min(asked, run.AiDecisions);
        if (asked == 0)
            return 0;
        return isOnlyAgent && calls.Count == run.AiDecisions ? calls.Take(asked).Sum() : (double)run.TokensUsed * asked / run.AiDecisions;
    }

    private static bool WentWell(AgentRun run, AgentClosedCase closed, AgentStepProgressState progress) =>
        run is { Status: AgentRunStatus.Done, TakenOverByUserId: null }
        && (progress is { State: AgentStepState.Done, Outcome: AgentStepOutcome.Ok } || IsCutShortByTheGoal(run, progress))
        && progress is { Visit: 0, Revisions: 0, Memory: { Answers.Count: 0, Pending: null } }
        && AgentCaseReview.SignalsOf(closed).Count == 0
        && closed.Waits.All(wait => wait.Kind is not (AgentWaitKind.Reply or AgentWaitKind.PersonalAccess) && wait.Option is not (AgentAnswerOptions.Reject or AgentAnswerOptions.Expired));

    // The last action reached the goal, checked by the code: the agent had nothing left to say.
    private static bool IsCutShortByTheGoal(AgentRun run, AgentStepProgressState progress) => run.StatusCode == AgentReasons.GoalReached && progress.State == AgentStepState.Active;

    private bool IsRead(string tool) => catalog.Find(tool)?.Descriptor.Effect == AgentToolEffect.Read;

    // What was remembered then is not written anywhere. When nothing changed since, it is what is remembered now.
    private async Task<IReadOnlyList<AgentRecalledMemory>?> MemoriesThenAsync(AgentFlowInUse used, AgentFlowStep step, AgentRun run, CancellationToken ct)
    {
        var about = AgentStepRecall.AboutOf(used.Definition, step);
        var now = AgentStepRecall.For(
            about, await recall.RecallAsync(run.OrgId, new AgentMemoryQuery(new AgentSubject(run.SubjectType, run.SubjectId, run.PropertyId, run.BookingId), run.FlowId, about, DryRun: true), ct));
        if (now.Count == 0)
            return now;

        var ids = now.Select(memory => memory.Id).ToList();
        return now.Any(memory => memory.Contradicted) || await db.AgentMemories.AsNoTracking().AnyAsync(memory => memory.OrgId == run.OrgId && ids.Contains(memory.Id) && memory.UpdatedAt > run.StartedAt, ct)
            ? null
            : now;
    }

    private async Task<List<AgentRun>> RunsAsync(Guid orgId, IReadOnlyList<AgentClosedCase> closed, CancellationToken ct)
    {
        var ids = closed.Where(one => one.Run.Status != AgentRunStatus.Cancelled && (one.Run.Status == AgentRunStatus.Done || AgentErrorKinds.Of(one.Run.StatusCode) is not null))
            .Select(one => one.Run.Id).Take(MostCases).ToList();
        return await db.AgentRuns.AsNoTracking()
            .Where(run => run.OrgId == orgId && ids.Contains(run.Id))
            .OrderByDescending(run => run.EndedAt).ThenBy(run => run.Id)
            .ToListAsync(ct);
    }

    private async Task<Dictionary<Guid, AgentFlowDefinition>> DefinitionsAsync(Guid orgId, List<AgentRun> runs, CancellationToken ct)
    {
        var ids = runs.Select(run => run.FlowVersionId).Distinct().ToList();
        var stored = await db.AgentFlowVersions.AsNoTracking().Where(version => version.OrgId == orgId && ids.Contains(version.Id)).Select(version => new { version.Id, version.DefinitionJson }).ToListAsync(ct);
        return stored.Select(version => (version.Id, Definition: AgentFlowDefinition.FromStored(version.DefinitionJson)))
            .Where(version => version.Definition is not null).ToDictionary(version => version.Id, version => version.Definition!);
    }

    private async Task<ILookup<Guid, int>> CallsAsync(Guid orgId, List<Guid> runIds, CancellationToken ct) =>
        (await db.AgentCalls.AsNoTracking()
            .Where(call => call.OrgId == orgId && call.RunId != null && runIds.Contains(call.RunId.Value) && call.Kind == AgentCallKind.Model)
            .OrderBy(call => call.At).ThenBy(call => call.Id)
            .Select(call => new { RunId = call.RunId!.Value, call.Tokens })
            .ToListAsync(ct))
        .ToLookup(call => call.RunId, call => call.Tokens);

    private sealed record StepWay(string StepKey, AgentStepWay Way, double Saved, int Recognized, IReadOnlyList<AgentRun> Runs);
}
