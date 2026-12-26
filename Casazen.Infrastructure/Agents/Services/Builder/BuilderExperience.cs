using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Routines.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// What an organization already accepted, to start from it the next time. Only a flow that was switched on teaches something, and only while it is on in the version that was accepted:
/// pausing it, deleting it, changing it by hand or going back to another version takes the trust away without anybody having to say so.
/// </summary>
public sealed partial class BuilderExperience(AppDbContext db, BuilderDirectory directory, BuilderSignals signals, TimeProvider clock, ILogger<BuilderExperience> logger)
{
    public const string KeyPrefix = "yours_";

    private const int MostRead = 60;
    private const int MostSignals = 300;
    private const int MaxAskedLength = 600;

    // Once can be an accident: what a person does not want is known from the second time, and what works from the fifth.
    private const int RefusedToLower = 2;
    private const int CasesToTrust = 5;

    private sealed record Plan(string Name, string Words, AgentFlowDefinition Definition, IReadOnlyList<AgentScriptDraft> Scripts, IReadOnlyList<AgentRoutineDraft> Routines);

    /// <param name="flows">The flows this person sees: what comes from one they cannot open is not told to them.</param>
    internal async Task<BuilderAbilities> WithAsync(Guid orgId, BuilderAbilities abilities, BuilderPlaces places, IReadOnlyList<AgentFlowView> flows, CancellationToken ct)
    {
        if (!abilities.HasSkill)
            return abilities;

        var seen = flows.ToDictionary(flow => flow.Flow.Id);
        var ids = seen.Keys.ToList();
        var known = await db.AgentBuilderExperiences.AsNoTracking()
            .Where(row => row.OrgId == orgId && (ids.Contains(row.FlowId) || db.AgentFlows.IgnoreQueryFilters().Any(flow => flow.Id == row.FlowId && flow.OrgId == orgId && flow.DeletedAt != null)))
            .OrderByDescending(row => row.CreatedAt).Take(MostRead).ToListAsync(ct);
        var signalled = await db.AgentBuilderSignals.AsNoTracking().Where(row => row.OrgId == orgId).OrderByDescending(row => row.CreatedAt).Take(MostSignals).ToListAsync(ct);
        abilities = abilities with { Answered = [.. signalled.Where(row => row.Kind == AgentBuilderSignalKind.Answer).Select(BuilderAnswered.Of)] };

        var rows = known.Where(row => seen.TryGetValue(row.FlowId, out var flow) && flow.Flow.Status == AgentFlowStatus.Active && flow.Flow.ActiveVersion == row.Version).ToList();
        var work = await WorkAsync(orgId, [.. rows.Select(row => row.FlowId)], ct);
        var lowered = Lowered(known, rows, signalled, seen, work);
        abilities = abilities with { Lowered = lowered, Ready = [.. abilities.Ready.Select(flow => flow with { IsLowered = lowered.Contains(BuilderSolution.Of(flow)) })] };
        if (rows.Count == 0)
            return abilities;

        var there = places.Houses.Concat(places.Suppliers).Concat(places.Colleagues).Concat(places.Owners).Select(name => name.Id).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var yours = new List<BuilderReadyFlow>();
        foreach (var row in rows.Where(row => !work.GetValueOrDefault(row.FlowId).Fails))
        {
            if (row.PlanJson is { } json && AgentJson.Read<Plan>(json) is { } plan && StillWorks(plan, abilities) && IdsIn(json).All(there.Contains))
            {
                yours.Add(new BuilderReadyFlow($"{KeyPrefix}{yours.Count + 1}", plan.Name, plan.Words, plan.Definition, plan.Scripts)
                {
                    Origin = BuilderReadyOrigin.Experience,
                    Routines = plan.Routines,
                    Asked = row.Asked,
                    FlowId = row.FlowId,
                    Works = work.GetValueOrDefault(row.FlowId).Good >= CasesToTrust,
                });
            }
        }

        return abilities with
        {
            Ready = [.. yours, .. abilities.Ready],
            Learned = [.. rows.Select(row => new BuilderLearned(CodesOf(row.Functions), CodesOf(row.Corrections), CodesOf(row.Refused)) { Events = EventsOf(row) })],
        };
    }

    /// <summary>How the flows did with the version that was accepted. One case that went wrong takes the trust away at once, and as many good ones as at the start give it back.</summary>
    private async Task<Dictionary<Guid, (int Good, bool Fails)>> WorkAsync(Guid orgId, List<Guid> flows, CancellationToken ct)
    {
        if (flows.Count == 0)
            return [];

        var runs = db.AgentRuns.AsNoTracking()
            .Where(run => run.OrgId == orgId && flows.Contains(run.FlowId) && !run.DryRun && db.AgentFlows.Any(flow => flow.Id == run.FlowId && flow.ActiveVersion == run.FlowVersionNumber));

        // An AI that does not answer says nothing of the flow.
        var others = AgentRunResults.ProviderErrorCodes;
        var wrong = runs.Where(run => (run.Status == AgentRunStatus.Failed || run.Status == AgentRunStatus.HandedOver || run.TakenOverByUserId != null) && (run.StatusCode == null || !others.Contains(run.StatusCode)));
        var good = await runs
            .Where(run => run.Status == AgentRunStatus.Done && run.TakenOverByUserId == null && !wrong.Any(bad => bad.FlowId == run.FlowId && (bad.EndedAt ?? bad.StartedAt) >= run.EndedAt))
            .GroupBy(run => run.FlowId).Select(group => new { group.Key, Count = group.Count() }).ToDictionaryAsync(group => group.Key, group => group.Count, ct);
        var failed = await wrong.Select(run => run.FlowId).Distinct().ToListAsync(ct);
        return flows.ToDictionary(id => id, id => (good.GetValueOrDefault(id), failed.Contains(id) && good.GetValueOrDefault(id) < CasesToTrust));
    }

    private static List<BuilderSolution> Lowered(
        List<AgentBuilderExperience> known, List<AgentBuilderExperience> on, List<AgentBuilderSignal> signalled, Dictionary<Guid, AgentFlowView> seen, Dictionary<Guid, (int Good, bool Fails)> work)
    {
        var good = on.Where(row => !work.GetValueOrDefault(row.FlowId).Fails).ToList();
        var wanted = good.Select(SolutionOf).OfType<BuilderSolution>().ToHashSet();
        var refused = signalled.Where(row => row.Kind == AgentBuilderSignalKind.Refused).GroupBy(row => row.Solution, StringComparer.Ordinal).Where(same => same.Count() >= RefusedToLower).Select(same => same.Key);
        var stopped = signalled.Where(row => row.Kind == AgentBuilderSignalKind.Stopped).Select(row => row.Solution);
        return
        [
            .. known.Except(good).Where(row => !IsStillLike(row, seen)).Select(SolutionOf).OfType<BuilderSolution>()
                .Concat(refused.Concat(stopped).Select(BuilderSolution.FromKey))
                .Distinct().Where(solution => !wanted.Contains(solution)),
        ];

        // Who changed only the words or the hour of a flow that is on still wants it.
        bool IsStillLike(AgentBuilderExperience row, Dictionary<Guid, AgentFlowView> flows) =>
            flows.GetValueOrDefault(row.FlowId) is { Flow.Status: AgentFlowStatus.Active } flow && flow.Flow.ActiveVersion != row.Version && SolutionOf(row) is { Kinds: var kinds, Functions: var functions }
            && BuilderSolution.Of(flow.Definition, []) is var now && now.Kinds == kinds && now.Functions == functions;
    }

    internal static BuilderSolution? SolutionOf(AgentBuilderExperience row) =>
        row.PlanJson is { } json && AgentJson.Read<Plan>(json) is { } plan ? BuilderSolution.Of(plan.Definition, plan.Routines) : null;

    private static IReadOnlyList<string> EventsOf(AgentBuilderExperience row) =>
        row.PlanJson is { } json && AgentJson.Read<Plan>(json) is { } plan ? [.. plan.Routines.Select(draft => draft.Routine.Event.ToString())] : [];

    internal static string PlanOf(BuilderReadyFlow flow) => AgentJson.Serialize(new Plan(flow.Name, flow.Description, flow.Definition, flow.Scripts, flow.Routines));

    /// <summary>The identifiers of houses and people written in the flow itself: it is about them and about nobody else.</summary>
    internal static IReadOnlyList<string> IdsIn(BuilderReadyFlow flow) =>
        IdsIn($"{flow.Definition.ToJson()} {string.Join(' ', flow.Scripts.Select(script => script.Code))} {AgentJson.Serialize(flow.Routines.Select(draft => draft.Routine))}");

    internal async Task RememberAsync(AgentRequest request, AgentRequestState state, AgentFlowView flow, BuilderAbilities abilities, CancellationToken ct)
    {
        if (!abilities.HasSkill || state.Learning is not { First: { } first } learning)
            return;

        AgentMetrics.RequestEnded(learning.Drafts > 1 ? BuilderOutcomes.Corrected : BuilderOutcomes.FirstTry);
        if (flow.Flow.Status != AgentFlowStatus.Active)
            return;

        var proposal = BuilderRoutines.Unprepared(state.Proposal!);
        proposal = proposal with { Definition = proposal.Definition.WithWaysOf(null) };
        var corrections = BuilderHints.Between(first, AgentDraftShape.Of(proposal));
        var row = await db.AgentBuilderExperiences.FirstOrDefaultAsync(item => item.OrgId == request.OrgId && item.FlowId == flow.Flow.Id, ct);
        var isChange = state.Proposal!.FlowId is not null;
        if (!isChange)
            await signals.WantedAsync(request.OrgId, BuilderSolution.Of(proposal.Definition, proposal.Routines), ct);
        if (row is null && isChange && corrections.Count == 0 && learning.Refused.Count == 0)
            return;

        var shield = BuilderShield.For(await directory.LoadAsync(request.OrgId, request.UserId, abilities.Reach, ct), state, abilities);

        // The words of a change («at nine and not at eight») say nothing of what the whole flow is for: without the ones it was first asked with, nobody could find it again.
        var plan = isChange && row?.PlanJson is null || proposal.Routines.Any(draft => draft.Replaces is not null)
            ? null
            : new Plan(proposal.Name, proposal.Words, proposal.Definition, proposal.Scripts, [.. proposal.Routines.Select(draft => new AgentRoutineDraft(draft.StepKey, draft.Routine))]);
        if (plan is not null && TextsOf(plan).Select(text => Id().Replace(text, string.Empty)).Any(text => shield.Protect(text) != text))
            plan = null;

        if (row is null)
        {
            row = new AgentBuilderExperience { OrgId = request.OrgId, FlowId = flow.Flow.Id };
            db.AgentBuilderExperiences.Add(row);
        }

        if (!isChange)
            row.Asked = AskedOf(request, state, shield);
        row.UserId = request.UserId;
        row.Version = flow.Flow.ActiveVersion;
        row.PlanJson = plan is null ? null : AgentJson.Serialize(plan);
        row.Functions = Join(BuilderFlowText.FunctionsOf(proposal.Definition));
        row.Corrections = Join(isChange ? BuilderHints.Merge(corrections, CodesOf(row.Corrections)) : corrections);
        row.Refused = Join(learning.Refused);
        row.Tokens = learning.Tokens;
        row.CreatedAt = clock.GetUtcNow().UtcDateTime;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            // The flow is on already: what was learned from it is not worth an error to the person, who would switch it on twice.
            db.Entry(row).State = EntityState.Detached;
            logger.LogWarning(ex, "The Builder could not keep what it learned from flow {FlowId} of org {OrgId}", flow.Flow.Id, request.OrgId);
            return;
        }

        logger.LogInformation(
            "The Builder learned from flow {FlowId} of org {OrgId}: plan {HasPlan}, corrections {Corrections}, refused {Refused}, {Tokens} tokens",
            row.FlowId, row.OrgId, plan is not null, row.Corrections, row.Refused, row.Tokens);
    }

    private static bool StillWorks(Plan plan, BuilderAbilities abilities) =>
        plan.Definition.Steps.All(step => abilities.Kinds.Contains(step.Kind) && step.Tools.All(name => abilities.Find(name) is not null))
        && plan.Routines.All(draft => abilities.Routine is { } may && RoutineProposalPrompt.StillRuns(draft.Routine, may))
        && AgentFlowDefinitionValidator.Validate(plan.Definition, abilities.Vocabulary).Count == 0;

    private static IEnumerable<string> TextsOf(Plan plan) =>
    [
        plan.Name, plan.Words, plan.Definition.Goal?.Text ?? string.Empty,
        .. plan.Definition.Steps.SelectMany(step => new[] { step.Name?.It, step.Message }).OfType<string>(),
        .. plan.Scripts.Select(script => script.Explanation),
        .. plan.Scripts.SelectMany(script => Quoted().Matches(script.Code).Select(match => match.Value)),
        .. plan.Routines.SelectMany(draft => new[] { draft.Routine.Name, draft.Routine.Summary }.Concat(draft.Routine.Actions.SelectMany(action => new[] { action.Message?.Body, action.Text })).OfType<string>()),
    ];

    private static string AskedOf(AgentRequest request, AgentRequestState state, AgentPromptShield shield)
    {
        var words = state.Names.SelectMany(name => new[] { name.Words, name.Label }).Where(name => !string.IsNullOrWhiteSpace(name)).OrderByDescending(name => name.Length)
            .Aggregate(request.Text, (text, name) => text.Replace(name, " ", StringComparison.OrdinalIgnoreCase));
        var asked = Spaces().Replace(Hidden().Replace(shield.Protect(words), " "), " ").Trim();
        return asked[..Math.Min(asked.Length, MaxAskedLength)];
    }

    internal static string Join(IEnumerable<string> codes)
    {
        var joined = string.Empty;
        foreach (var code in codes.Distinct(StringComparer.Ordinal).Where(code => joined.Length + code.Length < AgentBuilderExperience.CodesMaxLength))
            joined = joined.Length == 0 ? code : $"{joined},{code}";
        return joined;
    }

    internal static string[] CodesOf(string codes) => codes.Split(',', StringSplitOptions.RemoveEmptyEntries);

    private static IReadOnlyList<string> IdsIn(string text) => [.. Id().Matches(text).Select(match => match.Value).Where(id => id != Guid.Empty.ToString("D")).Distinct(StringComparer.OrdinalIgnoreCase)];

    [GeneratedRegex("[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex Id();

    [GeneratedRegex(@"\[[^\[\]]{1,40}\]", RegexOptions.CultureInvariant)]
    private static partial Regex Hidden();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();

    // The numbers of the code are not anybody's: only what it writes between quotes can be a name or a contact.
    [GeneratedRegex("""(?<=["'`])[^"'`\n]{3,}(?=["'`])""", RegexOptions.CultureInvariant)]
    private static partial Regex Quoted();
}
