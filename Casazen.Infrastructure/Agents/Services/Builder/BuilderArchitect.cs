using System.Collections.Frozen;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What the code found in a plan that is already valid.</summary>
/// <param name="Changed">The codes of what the code put right by itself.</param>
/// <param name="Doubts">What only the model can put right. The plan is good enough to be used as it is if it does not.</param>
/// <param name="Saving">The tokens of a month that the doubts on the way of working could save.</param>
internal sealed record BuilderReview(AgentRequestProposal Proposal, IReadOnlyList<string> Changed, IReadOnlyList<BuilderProblem> Doubts, BuilderEstimate Cost, long Saving);

/// <summary>
/// Chooses the lightest way to do what a plan does: a rule and not the model decides whether a step deserves an AI. What gives the same result with less is changed here, anything else is
/// asked once. A step the person already has, or that comes from a ready flow, is never touched.
/// </summary>
internal static class BuilderArchitect
{
    public const string FunctionTwice = "pattern.function_twice";
    public const string SkillNotUsed = "pattern.skill_not_used";
    public const string CheckTwice = "pattern.check_twice";
    public const string AgentNotNeeded = "pattern.agent_not_needed";
    public const string CheckByAi = "pattern.check_by_ai";
    public const string ActionByAi = "pattern.action_by_ai";
    public const string AgentTwice = "pattern.agent_twice";

    private const string Family = "pattern.";
    private const int FunctionsOfAJobToExplore = 3;

    private static readonly FrozenSet<string> Understands = FrozenSet.ToFrozenSet(
        ["guests.read_message", "guests.requests", "guests.reply", "guide.status", "guide.save_section", "properties.read_document", "properties.update", "properties.missing", "help.search"], StringComparer.Ordinal);

    private static readonly FrozenSet<string> StartsWithWords = FrozenSet.ToFrozenSet(["guestMessageReceived", "reviewReceived"], StringComparer.Ordinal);

    // What an agent would only read is what these checks verify with a rule.
    private static readonly FrozenDictionary<string, string[]> CheckedBy = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["cleaning.status"] = [BuilderTrade.CleaningCompleted, "cleaning.accepted", "cleaning.photosPresent"],
        ["cleaning.proof"] = ["cleaning.photosPresent", BuilderTrade.WorkChecked],
        ["compliance.expected"] = ["compliance.accounted", "compliance.proven"],
        ["istat.outcome.fetch"] = ["istat.month_accounted", "compliance.proven"],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // Its words are for a person who has to act on them: the check would give the same yes or no, and nobody would read why.
    private static readonly FrozenSet<string> WorthExplaining = FrozenSet.ToFrozenSet(["compliance.expected", "istat.outcome.fetch"], StringComparer.Ordinal);

    public static bool IsAboutPattern(string code) => code.StartsWith(Family, StringComparison.Ordinal);

    /// <param name="before">What the plan is written over: the draft, the flow that is on, the ready one.</param>
    /// <param name="known">The routines that are already in it.</param>
    public static BuilderReview Review(AgentRequestProposal proposal, AgentFlowDefinition? before, IEnumerable<AgentRoutineDraft> known, BuilderContext context)
    {
        var abilities = context.Abilities;
        var written = proposal.Definition;
        var (definition, codes) = Lighter(written, before, abilities);
        var (complete, added) = BuilderTrade.WithMissingChecks(definition, before, abilities);
        var changed = codes.Concat(added).ToList();
        if (changed.Count > 0 && AgentFlowDefinitionValidator.Validate(complete, abilities.Vocabulary).Count > 0)
            (complete, changed) = (written, []);

        var there = before is null ? [] : ProblemsOf(before, null, abilities).Select(problem => problem.Problem.Code).ToHashSet(StringComparer.Ordinal);
        var found = ProblemsOf(complete, before, abilities).Where(problem => !there.Contains(problem.Problem.Code)).ToList();
        var routines = proposal.Routines.Except(known, ReferenceEqualityComparer.Instance).Cast<AgentRoutineDraft>()
            .SelectMany(draft => BuilderTrade.ProblemsOf(draft, $"{BuilderSteps.PathOf(IndexIn(written, draft.StepKey))}.routine"));
        var doubts = found.Select(item => item.Problem with { Path = AsWritten(item.Problem.Path, complete, written) }).Concat(routines).DistinctBy(problem => (problem.Code, problem.Path)).ToList();

        var cost = BuilderCosts.Of(complete, context, proposal.PropertyIds);
        var atStake = found.Where(item => item.Step is not null).Select(item => item.Step!).DistinctBy(step => step.Key).Sum(step => BuilderCosts.OfStep(step, abilities));
        return new BuilderReview(
            changed.Count == 0 ? proposal : proposal with { Definition = complete, Why = proposal.Why.Where(why => complete.Find(why.Key) is not null).ToDictionary(StringComparer.Ordinal) },
            [.. changed.Distinct(StringComparer.Ordinal)], doubts, cost, Math.Min(atStake, cost.PerCase) * cost.CasesPerMonth);
    }

    private static (AgentFlowDefinition Definition, List<string> Codes) Lighter(AgentFlowDefinition definition, AgentFlowDefinition? before, BuilderAbilities abilities)
    {
        var codes = new List<string>();
        foreach (var step in definition.Steps.Where(step => step.Kind == AgentStepKind.Agent && !BuilderSteps.IsKept(step, before)).ToList())
        {
            if (IsCheckedRightAfter(definition, step, abilities))
            {
                definition = BuilderSteps.Without(definition, step);
                codes.Add(CheckTwice);
                continue;
            }

            var lighter = step;

            // Preparing a payment twice prepares it once, and the step after does it whatever the agent decided.
            if (step.Tools.Count > 1 && step.Tools.Contains(BuilderTrade.PreparePayment)
                && definition.Steps.Any(other => other is { When: null, Target: AgentBuiltinKeys.SupplierPayment } && BuilderSteps.Before(definition, other).Any(parent => parent.Key == step.Key)))
            {
                lighter = lighter with { Tools = [.. lighter.Tools.Where(name => name != BuilderTrade.PreparePayment)] };
                codes.Add(FunctionTwice);
            }

            if (lighter.Tools.Count > 0 && lighter.Skills.Where(skill => !IsOfNoUse(skill, lighter.Tools, abilities)).ToList() is var useful && useful.Count < lighter.Skills.Count)
            {
                lighter = lighter with { Skills = useful };
                codes.Add(SkillNotUsed);
            }

            if (!ReferenceEquals(lighter, step))
                definition = definition with { Steps = [.. definition.Steps.Select(other => other.Key == step.Key ? lighter : other)] };
        }

        // Without an agent left nothing has decisions to count.
        return (codes.Contains(CheckTwice) && !definition.UsesAi() ? definition with { Loop = null } : definition, codes);
    }

    private static bool IsOfNoUse(string skill, IReadOnlyList<string> tools, BuilderAbilities abilities)
    {
        var owners = abilities.Specialists.Where(specialist => specialist.Skills.Contains(skill)).ToList();
        return owners.Count > 0 && owners.TrueForAll(specialist => !specialist.Tools.Intersect(tools).Any());
    }

    private static bool IsCheckedRightAfter(AgentFlowDefinition definition, AgentFlowStep step, BuilderAbilities abilities)
    {
        if (step.When is not null || step.OnReject is not null || !OnlyLooks(step, abilities) || step.Tools.Any(WorthExplaining.Contains) || BuilderSteps.IsLookedAt(definition, step.Key))
            return false;

        return definition.Steps.Where(other => other.After.Contains(step.Key)).ToList() is [{ Kind: AgentStepKind.Check, When: null } check]
            && step.Tools.All(name => CheckedBy[name].Intersect(check.Input).Any());
    }

    private static IEnumerable<(BuilderProblem Problem, AgentFlowStep? Step)> ProblemsOf(AgentFlowDefinition definition, AgentFlowDefinition? before, BuilderAbilities abilities)
    {
        for (var i = 0; i < definition.Steps.Count; i++)
        {
            if (definition.Steps[i] is { Kind: AgentStepKind.Agent } step && !BuilderSteps.IsKept(step, before) && PatternOf(definition, step, BuilderSteps.PathOf(i), abilities) is { } problem)
                yield return (problem, step);
        }

        foreach (var problem in BuilderTrade.ProblemsOf(definition))
            yield return (problem, null);
    }

    private static BuilderProblem? PatternOf(AgentFlowDefinition definition, AgentFlowStep step, string path, BuilderAbilities abilities)
    {
        const string Unless = ". If it really has to understand something, keep it and say what in why";
        if (step.Tools.Count == 0 || BuilderCosts.IsRare(step) || HasSomethingToUnderstand(definition, step))
            return null;

        if (OnlyLooks(step, abilities) && abilities.Kinds.Contains(AgentStepKind.Check) && step.Tools.SelectMany(name => CheckedBy[name]).FirstOrDefault(abilities.Vocabulary.Checks.Contains) is { } check)
            return new BuilderProblem(CheckByAi, path, $"a check step with {check} gives the same answer without an agent{Unless}");

        if (step.Tools.All(name => name is BuilderTrade.PreparePayment or "supplier.requests") && step.Tools.Contains(BuilderTrade.PreparePayment) && HasTarget(abilities, AgentBuiltinKeys.SupplierPayment))
            return new BuilderProblem(ActionByAi, path, $"the builtin step {AgentBuiltinKeys.SupplierPayment} does it without an agent{Unless}");

        if (step.After is [var only] && step.When is null && definition.Find(only) is { Kind: AgentStepKind.Agent, When: null } first && step.Tools.All(first.Tools.Contains) && !BuilderSteps.IsLookedAt(definition, first.Key))
            return new BuilderProblem(AgentTwice, path, $"it has the functions of {first.Key}, which comes right before it: one agent does both, with both tasks in message");

        return abilities.Kinds.Contains(AgentStepKind.Script) && !Explores(step, abilities)
            ? new BuilderProblem(AgentNotNeeded, path, $"it reads no text and no photo, so rules on data are enough: write it as a script, with kind, code and explanation{Unless}")
            : null;
    }

    private static bool OnlyLooks(AgentFlowStep step, BuilderAbilities abilities) => step.Tools.Count > 0 && step.Tools.All(name => CheckedBy.ContainsKey(name) && abilities.Find(name) is { Effect: AgentToolEffect.Read });

    // Free words come from who writes to the house, from another service, from a person who starts the flow, or from an agent that read them before.
    private static bool HasSomethingToUnderstand(AgentFlowDefinition definition, AgentFlowStep step) =>
        step.Tools.Any(Understands.Contains)
        || definition.Triggers.All(start => start.Kind == AgentTriggerKind.Request)
        || definition.Triggers.Any(start => start.Kind == AgentTriggerKind.Webhook || (start.Event is { } name && StartsWithWords.Contains(name)))
        || BuilderSteps.Before(definition, step).Any(other => other.Kind == AgentStepKind.Agent && other.Tools.Any(Understands.Contains));

    // What to do next depends on what was found, and there is more than one thing it can do.
    private static bool Explores(AgentFlowStep step, BuilderAbilities abilities)
    {
        var tools = step.Tools.Select(abilities.Find).OfType<AgentToolDescriptor>().ToList();
        return tools.Count >= FunctionsOfAJobToExplore && tools.Exists(tool => tool.Effect == AgentToolEffect.Read) && tools.Exists(tool => tool.Effect != AgentToolEffect.Read);
    }

    private static bool HasTarget(BuilderAbilities abilities, string target) =>
        abilities.Kinds.Contains(AgentStepKind.Builtin) && abilities.Targets.GetValueOrDefault(AgentStepKind.Builtin)?.Any(known => known.Target == target) == true;

    private static int IndexIn(AgentFlowDefinition definition, string key) => definition.Steps.Select(step => step.Key).ToList().IndexOf(key);

    // The model corrects the steps in the order it wrote them, and the code may have added or taken away one.
    private static string AsWritten(string path, AgentFlowDefinition now, AgentFlowDefinition written)
    {
        for (var i = 0; i < now.Steps.Count; i++)
        {
            if (path == BuilderSteps.PathOf(i) && IndexIn(written, now.Steps[i].Key) is >= 0 and var at)
                return BuilderSteps.PathOf(at);
        }

        return path;
    }
}
