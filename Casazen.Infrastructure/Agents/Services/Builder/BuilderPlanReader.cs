using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Casazen.Infrastructure.Routines.Services;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What is wrong in a plan. The model reads the text; the log only has the code, because the text can quote what the person or the model wrote.</summary>
internal sealed record BuilderProblem(string Code, string Path, string Text)
{
    public const string NamesSomebody = "agent.names_somebody";
    public const string WhyMissing = "agent.why_missing";
    public const string CanBePrepared = "cannot.can_be_prepared";
    public const string NotDescribed = "function.not_described";
    public const string ReadyDoesIt = "cannot.ready_does_it";
    public const string CardDoesIt = "cannot.card_does_it";
    public const string NotTheEnd = "starts.not_the_end";
    public const string OtherHouses = "flow.other_houses";
    public const string AlreadyThere = "flow.already_there";
    public const string ScriptStops = "script.stops";
    public const string TellsNobody = "script.tells_nobody";

    public override string ToString() => Path.Length == 0 ? Text : $"{Path}: {Text}";
}

/// <summary><paramref name="Problems"/> go back to the model, which puts the flow right. <paramref name="Blocked"/> does not: the person cannot have that function.</summary>
internal sealed record BuilderDraft(AgentRequestProposal? Proposal, IReadOnlyList<BuilderProblem> Problems, BuilderBlocked? Blocked = null)
{
    public static BuilderDraft Wrong(string code, string path, string text) => new(null, [new BuilderProblem(code, path, text)]);
}

/// <summary>
/// Turns what the model wrote into a definition. Everything that is a rule and not a choice is written here and not asked to the model: the limits, the amount, the
/// confirmations, the houses the person reaches, who may use what.
/// </summary>
internal static partial class BuilderPlanReader
{
    private const int MaxAiDecisions = 12;
    private const int StepsPerStep = 3;
    private const int MinWhyLength = 15;

    public static BuilderDraft Read(
        PlanAnswer plan, BuilderContext context, AgentFlowView? changed, AgentRequestProposal? previous, IAgentScriptAnalyzer? analyzer, int checkInLinkDays)
    {
        var problems = new List<BuilderProblem>();
        var ready = context.Abilities.Ready.FirstOrDefault(flow => flow.Key == plan.Ready?.Trim());
        if (ready is null && !string.IsNullOrWhiteSpace(plan.Ready))
            return BuilderDraft.Wrong("ready.unknown", "ready", $"\"{plan.Ready}\" is not one of the ready flows");
        if (plan.Steps is not { Count: > 0 } planned)
            return BuilderDraft.Wrong("steps.missing", "steps", "the flow has no steps. Write all of them, each with key, kind and what its kind needs, or give in ready the key of the ready flow that does the job");

        // What the model leaves out stays as it is in the last thing the person saw: the draft, the flow that is on, the ready one.
        var before = (previous is not null && previous.FlowId == changed?.Flow.Id ? previous.Definition : null) ?? changed?.Definition ?? ready?.Definition;
        var parts = new Parts(plan, context, changed, previous, ready, analyzer, checkInLinkDays, problems);

        var steps = new List<AgentFlowStep>();
        for (var i = 0; i < planned.Count; i++)
        {
            if (parts.StepOf(planned[i], At("steps", i)) is { } step)
                steps.Add(step);
        }

        if (parts.Blocked is { } blocked)
            return new BuilderDraft(null, [], blocked);
        if (problems.Count > 0)
            return new BuilderDraft(null, problems);

        if (plan.Starts?.Any(start => start.Kind == AgentTriggerKind.Webhook) == true && !context.Abilities.TakesCalls)
            return BuilderDraft.Wrong("starts.kind_unavailable", "starts", "\"webhook\" cannot be used here");

        var definition = DefinitionOf(plan, context, changed, before, steps);
        var used = BuilderFlowText.FunctionsOf(definition);
        if (context.Abilities.Blocked.FirstOrDefault(item => used.Contains(item.Tool.Name)) is { } denied)
            return new BuilderDraft(null, [], denied);

        if (steps.Exists(step => step.Kind == AgentStepKind.Routine) && !definition.IsOnlyRoutine() && !context.Abilities.RoutineAmongSteps)
            problems.Add(new BuilderProblem("routine.not_alone", "steps", "a routine must be the only step of the flow"));
        for (var i = 0; i < planned.Count; i++)
        {
            if (planned[i].Spends == true && !WaitsForAYes(definition, steps[i]))
                problems.Add(new BuilderProblem("step.spends_without_yes", At("steps", i), "it spends or cannot be taken back, so a confirm step has to come before it. If that step has a when, this one needs when \"step.KEY.ok\" with its key"));
        }

        problems.AddRange(AgentFlowDefinitionValidator.Validate(definition, context.Abilities.Vocabulary).Select(problem => new BuilderProblem(problem.Code, AsWritten(problem.Path), BuilderPlanFaults.Of(problem.Code))));
        if (plan.MaxAmount is { } wanted && !definition.IsOnlyRoutine() && definition.Limits?.MaxAmount != wanted)
            problems.Add(new BuilderProblem("amount.not_said", "maxAmount", string.Create(CultureInfo.InvariantCulture, $"the person never said {wanted}. Leave it out, or ask how much it may spend at most")));
        var houses = parts.HousesOf(plan.Houses);
        if (problems.Count > 0)
            return new BuilderDraft(null, problems);

        var name = changed is null ? FreeName(context, plan.Name ?? previous?.Name ?? ready?.Name ?? definition.Goal!.Text) : changed.Flow.Name;
        return new BuilderDraft(
            new AgentRequestProposal(name, definition)
            {
                Words = context.Refs.InText(plan.Words) ?? definition.Goal!.Text,
                Scripts = parts.Scripts,
                Routines = parts.Routines,
                Why = parts.Why,
                PropertyIds = houses,
                Houses = [.. (houses ?? []).Select(context.Places.HouseName).OfType<string>()],
                ChangesHouses = changed is not null && plan.Houses is not null,
                FlowId = changed?.Flow.Id,
                BaseVersion = changed?.Flow.ActiveVersion,
                LinkedRoutines = definition.IsOnlyRoutine() ? [] : parts.LinkedRoutines,
            },
            []);
    }

    // The model corrects what it wrote, and the definition calls two of its members in another way.
    private static string AsWritten(string path) =>
        path.StartsWith("triggers", StringComparison.Ordinal) ? $"starts{path["triggers".Length..]}" : path is "goal.text" ? "goal" : path.StartsWith("goal.", StringComparison.Ordinal) ? path["goal.".Length..] : path;

    private static AgentFlowDefinition DefinitionOf(PlanAnswer plan, BuilderContext context, AgentFlowView? changed, AgentFlowDefinition? before, List<AgentFlowStep> steps)
    {
        var definition = new AgentFlowDefinition { Steps = steps };
        var goal = Cut(context.Refs.InText(plan.Goal), AgentFlowDefinitionValidator.MaxGoalLength) ?? before?.Goal?.Text ?? Cut(context.Refs.InText(plan.Words ?? plan.Name), AgentFlowDefinitionValidator.MaxGoalLength) ?? string.Empty;
        if (definition.IsOnlyRoutine())
            return definition with { Goal = new AgentFlowGoal { Text = goal }, Limits = before?.Limits ?? new AgentFlowLimits(), Ask = [] };

        var checks = plan.Checks ?? before?.Goal?.Checks ?? [];
        var deadline = plan.Deadline ?? before?.Goal?.Deadline;
        var limits = before?.Limits ?? new AgentFlowLimits();
        return definition with
        {
            Goal = new AgentFlowGoal { Text = goal, Checks = checks.Count > 0 ? [.. checks.Distinct(StringComparer.Ordinal)] : [AgentFlowPlanner.StepsCompletedCheck], Deadline = deadline },
            Triggers = StartsOf(plan, context, before),
            Loop = definition.UsesAi() ? LoopOf(before, steps) : before?.Loop,
            Limits = limits with
            {
                MaxSteps = Math.Clamp(steps.Count * StepsPerStep, limits.MaxSteps, AgentFlowDefinitionValidator.HighestStepLimit),
                MaxAmount = AmountOf(plan, context, changed),
            },
            Ask = AsksOf(plan, context, before, steps, deadline is not null),
        };
    }

    // The key of the address other services call is made by a person: a start of this kind that the model forgets would close it.
    private static List<AgentFlowTrigger> StartsOf(PlanAnswer plan, BuilderContext context, AgentFlowDefinition? before)
    {
        if (plan.Starts is null && before is not null)
            return [.. before.Triggers];

        var starts = (plan.Starts ?? []).Select(start => start with
        {
            Days = [.. (start.Days ?? []).Distinct().Order()],
            Time = start.Kind != AgentTriggerKind.Schedule ? null : TimeOnly.TryParse(start.Time, CultureInfo.InvariantCulture, out var time) ? time.ToString("HH:mm", CultureInfo.InvariantCulture) : start.Time,
            OffsetHours = start.Event is { } name && context.Abilities.Vocabulary.EventsWithOffset.Contains(name) ? start.OffsetHours : null,
            Event = start.Kind == AgentTriggerKind.Event ? start.Event : null,
            Fields = start.Kind == AgentTriggerKind.Webhook ? [.. (start.Fields ?? []).Distinct(StringComparer.Ordinal)] : [],
        }).ToList();
        if (starts.TrueForAll(start => start.Kind != AgentTriggerKind.Webhook))
            starts.AddRange(before?.Triggers.Where(trigger => trigger.Kind == AgentTriggerKind.Webhook) ?? []);
        return starts;
    }

    private static AgentFlowLoop LoopOf(AgentFlowDefinition? before, List<AgentFlowStep> steps)
    {
        var known = before?.Loop;
        return new AgentFlowLoop
        {
            Kind = known?.Kind ?? AgentLoopRules.Kinds[0],
            MaxAiDecisions = known?.MaxAiDecisions ?? MaxAiDecisions,
            MaxRevisions = Math.Max(known?.MaxRevisions ?? 1, steps.Max(step => step.OnReject?.Max ?? 0)),
            OnTransientError = known?.OnTransientError ?? AgentLoopRules.RetryOnce,
            OnFailure = known?.OnFailure ?? AgentLoopRules.HandOver,
        };
    }

    // How much a flow may spend is said by the person, with a number they wrote. Any other amount is the one of the organization.
    private static decimal? AmountOf(PlanAnswer plan, BuilderContext context, AgentFlowView? changed)
    {
        var known = changed is null ? context.Abilities.Rules.DefaultMaxAmount : changed.Flow.MaxAmount;
        if (plan.MaxAmount is not { } wanted || wanted > AgentFlowDefinitionValidator.HighestAmount)
            return known;

        return Amounts(context.Said).Contains(wanted) || (changed is null && wanted <= context.Abilities.Rules.DefaultMaxAmount) ? wanted : known;
    }

    internal static IReadOnlySet<decimal> Numbers(string text) => Numbers(text, _ => true);

    /// <summary>The numbers they wrote that can be the most a flow spends: «supera i 500 euro» says when it works, «3 giorni prima» counts days.</summary>
    internal static IReadOnlySet<decimal> Amounts(string text) => Numbers(text, number => BuilderSpareQuestions.CanBeSpent(text, number));

    private static HashSet<decimal> Numbers(string text, Func<Match, bool> counts)
    {
        var numbers = new HashSet<decimal>();
        foreach (var match in Number().Matches(text).Where(counts))
        {
            // «1.200» and «1,200» are twelve hundred, «59,90» is not: both readings of a doubtful one count, because each of them is what the person wrote.
            foreach (var written in new[] { match.Value.Replace(".", string.Empty, StringComparison.Ordinal).Replace(',', '.'), match.Value.Replace(",", string.Empty, StringComparison.Ordinal) })
            {
                if (decimal.TryParse(written, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                    numbers.Add(number);
            }
        }

        return numbers;
    }

    private static List<string> AsksOf(PlanAnswer plan, BuilderContext context, AgentFlowDefinition? before, List<AgentFlowStep> steps, bool hasDeadline)
    {
        var used = steps.SelectMany(step => step.Tools).Distinct(StringComparer.Ordinal).ToList();
        var asks = new List<string> { AgentReasons.ToolAmountOverLimit };
        // A flow with a deadline of its own may leave this question to a control that knows more about the work.
        if (hasDeadline && (before is null || plan.Deadline is not null || before.Ask.Contains(AgentReasons.DeadlineAtRisk)))
            asks.Add(AgentReasons.DeadlineAtRisk);
        asks.AddRange(used.Where(name => context.Abilities.Find(name) is { } tool && (tool.Effect == AgentToolEffect.SensitiveWrite || tool.Confirmation == AgentConfirmation.Always)));
        asks.AddRange((plan.Ask ?? before?.Ask ?? []).Where(code => used.Contains(code) || context.Abilities.Vocabulary.Checks.Contains(code)));
        return [.. asks.Distinct(StringComparer.Ordinal)];
    }

    // A question that was skipped lets the steps after it go on, with a yes nobody gave.
    private static bool WaitsForAYes(AgentFlowDefinition definition, AgentFlowStep step)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(step.After);
        while (queue.TryDequeue(out var key))
        {
            if (!seen.Add(key) || definition.Find(key) is not { } parent)
                continue;
            if (parent.Kind == AgentStepKind.Confirm && (parent.When is null || step.When == $"step.{key}.ok"))
                return true;
            foreach (var next in parent.After)
                queue.Enqueue(next);
        }

        return false;
    }

    internal static string FreeName(BuilderContext context, string wanted)
    {
        var name = Cut(context.Refs.InText(wanted), AgentFlowDefinitionValidator.MaxNameLength)!;
        var taken = context.Flows.Select(flow => AgentFlow.NormalizeName(flow.Flow.Name)).ToHashSet(StringComparer.Ordinal);
        var free = name;
        for (var number = 2; taken.Contains(AgentFlow.NormalizeName(free)); number++)
            free = string.Create(CultureInfo.InvariantCulture, $"{name} ({number})");
        return free;
    }

    internal static string? Cut(string? text, int most) =>
        text?.Trim() is not { Length: > 0 } clean ? null : clean.Length <= most ? clean : clean[..(most - 1)].TrimEnd() + "…";

    internal static string KeyOf(string key) => NotInKey().Replace(key.Trim().ToLowerInvariant(), "-").Trim('-', '_') is { Length: > 0 } clean ? clean[..Math.Min(clean.Length, 60)] : key;

    private static string At(string path, int index) => string.Create(CultureInfo.InvariantCulture, $"{path}[{index}]");

    [GeneratedRegex(@"\d+(?:[.,]\d+)*", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    [GeneratedRegex(@"[^a-z0-9_-]+", RegexOptions.CultureInvariant)]
    private static partial Regex NotInKey();

    private sealed class Parts(
        PlanAnswer plan, BuilderContext context, AgentFlowView? changed, AgentRequestProposal? previous, BuilderReadyFlow? ready, IAgentScriptAnalyzer? analyzer, int checkInLinkDays,
        List<BuilderProblem> problems)
    {
        private readonly List<AgentScriptDraft> _scripts = [];
        private readonly List<AgentRoutineDraft> _routines = [];
        private readonly List<string> _linked = [];
        private readonly Dictionary<string, string> _why = new(StringComparer.Ordinal);

        public IReadOnlyList<AgentScriptDraft> Scripts => _scripts;

        public IReadOnlyList<AgentRoutineDraft> Routines => _routines;

        public IReadOnlyList<string> LinkedRoutines => _linked;

        public IReadOnlyDictionary<string, string> Why => _why;

        public BuilderBlocked? Blocked { get; private set; }

        public AgentFlowStep? StepOf(PlanStep planned, string path)
        {
            var key = KeyOf(planned.Key);
            if (planned.Keep == true && Kept(key, planned, path) is { } kept)
                return kept;
            if (!Enum.TryParse<AgentStepKind>(planned.Kind, ignoreCase: true, out var kind) || !Enum.IsDefined(kind))
                return Problem("step.kind_missing", path, $"there is no step \"{key}\" to keep, so it needs a kind");
            if (!context.Abilities.Kinds.Contains(kind))
                return Problem("step.kind_unavailable", $"{path}.kind", $"\"{planned.Kind}\" cannot be used here");

            var step = new AgentFlowStep
            {
                Key = key,
                Kind = kind,
                After = [.. (planned.After ?? []).Select(KeyOf).Distinct(StringComparer.Ordinal)],
                When = string.IsNullOrWhiteSpace(planned.When) ? null : planned.When.Trim(),
                Name = NameOf(planned),
                OnReject = planned.OnReject is { } back ? back with { To = KeyOf(back.To) } : null,
            };
            return kind switch
            {
                AgentStepKind.Agent => AgentOf(step, planned, path),
                AgentStepKind.Check => step with { Input = [.. (planned.Checks ?? planned.Input ?? []).Distinct(StringComparer.Ordinal)] },
                AgentStepKind.Confirm => step with { Message = TaskOf(planned), Input = ShownOf(planned, step.After) },
                AgentStepKind.Script => ScriptOf(step, planned, path),
                AgentStepKind.Routine => RoutineOf(step, planned, path),
                _ => TargetOf(step, planned, path),
            };
        }

        public IReadOnlyList<Guid>? HousesOf(IReadOnlyList<string>? references)
        {
            var reached = context.Abilities.Reach.PropertyIds;
            if (references is null && changed is not null)
                return changed.Flow.PropertyIds;
            if (references is not { Count: > 0 } || AreInvented(references))
                return previous is { PropertyIds: { } before } && references is not { Count: 0 } ? before : reached is null ? null : [.. reached.Order()];

            var houses = new List<Guid>();
            for (var i = 0; i < references.Count; i++)
            {
                var name = context.Refs.Name(references[i]) ?? (BuilderDirectory.Match(context.Places.Houses, references[i]) is [var only] ? only : null);
                if (name is { Kind: AgentRequestNameKind.House, Id: { } id } && Guid.TryParse(id, out var house))
                    houses.Add(house);
                else
                    problems.Add(new BuilderProblem("house.unknown", At("houses", i), $"\"{references[i]}\" is not the reference of a house"));
            }

            return [.. houses.Distinct().Order()];
        }

        // The person named no house, and the model wrote a supplier or a word of its own where the houses go. A house they did write and CasaZen does not know still goes back.
        private bool AreInvented(IReadOnlyList<string> references) => context.State.Names.All(name => name.Kind != AgentRequestNameKind.House)
            && references.All(reference => context.Refs.Name(reference) is not null
                                           || (BuilderDirectory.Match(context.Places.Houses, reference).Count == 0 && !context.Said.Contains(reference.Trim(), StringComparison.OrdinalIgnoreCase)));

        private AgentFlowStep? Kept(string key, PlanStep planned, string path)
        {
            if (previous?.Definition.Find(key) is { } drafted)
            {
                _scripts.AddRange(previous.Scripts.Where(script => script.StepKey == key));
                _routines.AddRange(previous.Routines.Where(routine => routine.StepKey == key));
                if (previous.Why.TryGetValue(key, out var why))
                    _why[key] = why;
                Link(drafted);
                return Moved(drafted, planned, path);
            }

            if (changed?.Definition.Find(key) is not { } saved)
            {
                if (ready?.Definition.Find(key) is not { } known)
                    return null;
                _scripts.AddRange(ready.Scripts.Where(script => script.StepKey == key));
                _routines.AddRange(ready.Routines.Where(routine => routine.StepKey == key));
                if (known.Kind == AgentStepKind.Agent && (context.Refs.InText(planned.Why) ?? known.Message) is { Length: > 0 } reason)
                    _why[key] = reason;
                return Moved(known, planned, path);
            }

            // The code travels with the draft, so that the trial runs all of it: the service would find the saved one, the trial of a draft would not.
            if (changed.Detail?.Scripts.FirstOrDefault(script => script.StepKey == key) is { } code)
                _scripts.Add(new AgentScriptDraft(key, code.Code, code.Explanation, code.AllowedFunctions));
            Link(saved);
            return Moved(saved, planned, path);
        }

        private AgentFlowStep Moved(AgentFlowStep step, PlanStep planned, string path)
        {
            var moved = step with
            {
                After = planned.After is { } after ? [.. after.Select(KeyOf).Distinct(StringComparer.Ordinal)] : step.After,
                When = string.IsNullOrWhiteSpace(planned.When) ? step.When : planned.When.Trim(),
            };
            if (step.Kind == AgentStepKind.Confirm && !string.IsNullOrWhiteSpace(planned.Message))
                return moved with { Message = TaskOf(planned) };
            if (step.Kind is AgentStepKind.Script or AgentStepKind.Webhook or AgentStepKind.Browser)
                return planned.Input is null ? moved : moved with { Input = InputOf(planned) };
            if (step.Kind != AgentStepKind.Agent)
                return moved;

            return moved with
            {
                Message = !string.IsNullOrWhiteSpace(planned.Message) && IsTask(planned.Message, path) ? TaskOf(planned) : step.Message,
                Input = ReadsOf(planned.Input is { Count: > 0 } ? InputOf(planned) : step.Input, moved.After),
            };
        }

        // The question shows the summary of the steps it reads: the ones right before it, when the plan names none.
        private static List<string> ShownOf(PlanStep planned, IReadOnlyList<string> after) => planned.Input is { Count: > 0 } ? InputOf(planned) : [.. after];

        private string? TaskOf(PlanStep planned) => Cut(context.Refs.InText(planned.Message), AgentFlowDefinitionValidator.MaxMessageLength);

        // An agent that names what it reads would not see the step just put before it.
        private static List<string> ReadsOf(IReadOnlyList<string> input, IReadOnlyList<string> after) => input.Count > 0 ? [.. input.Union(after)] : [];

        private void Link(AgentFlowStep step)
        {
            if (step.Kind == AgentStepKind.Routine && context.Abilities.Routines.FirstOrDefault(routine => routine.Id.ToString("D") == step.Routine) is { } linked)
                _linked.Add(linked.Name);
        }

        private AgentFlowStep? AgentOf(AgentFlowStep step, PlanStep planned, string path)
        {
            if (context.Refs.InText(planned.Why) is not { Length: >= MinWhyLength } why)
                return Problem(BuilderProblem.WhyMissing, $"{path}.why", "an agent needs the reason why a routine, a check or a script is not enough. When its functions are always called in the same way, with conditions on data, write the step as a script, with kind, code and explanation. Otherwise add why");
            if (ToolsOf(planned, path) is not { } tools || !IsTask(planned.Message, path))
                return null;

            _why[step.Key] = why;
            return step with
            {
                Tools = tools,
                Message = TaskOf(planned),
                Input = ReadsOf(InputOf(planned), step.After),
                Skills = [.. (planned.Skills ?? []).Distinct(StringComparer.Ordinal)],
                AgentName = Cut(context.Refs.InText(planned.AgentName), 40) ?? step.Name?.It,
            };
        }

        // At work an agent reads identifiers and never names: a preference for somebody written in its task would be ignored without a word.
        private bool IsTask(string? message, string path)
        {
            if (context.Refs.NamedIn(message) is not { } reference)
                return true;

            Problem(BuilderProblem.NamesSomebody, $"{path}.message", context.Abilities.Kinds.Contains(AgentStepKind.Script)
                ? $"an agent never sees names, so \"{reference}\" means nothing to it. Put a script before it that returns the reference, for example return {{ askFirst: \"{reference}\" }}, and speak of askFirst in message"
                : $"an agent never sees names, so \"{reference}\" means nothing to it. Do without it, or use \"cannot\"");
            return false;
        }

        private AgentFlowStep? ScriptOf(AgentFlowStep step, PlanStep planned, string path)
        {
            if (string.IsNullOrWhiteSpace(planned.Code) || string.IsNullOrWhiteSpace(planned.Explanation))
                return Problem("script.incomplete", path, "a script needs code and explanation");
            if (context.Refs.InCode(planned.Code) is not { } code)
                return Problem("script.names_unknown", $"{path}.code", KnownSomebody());
            if (ToolsOf(planned, path) is not { } tools)
                return null;
            if (analyzer is null)
                return Problem("step.kind_unavailable", $"{path}.kind", "\"script\" cannot be used here");

            if (analyzer.Analyze(code, tools) is { Ok: false } analysis)
            {
                problems.AddRange(analysis.Problems.Select(problem => new BuilderProblem($"script.{problem.Split(':', '@')[0]}", $"{path}.code", problem + FunctionsLike(problem))));
                return null;
            }

            _scripts.Add(new AgentScriptDraft(step.Key, code, Cut(context.Refs.InText(planned.Explanation), 400)!, tools));
            return step with { Script = step.Key, Tools = tools, Input = InputOf(planned) };
        }

        private string KnownSomebody()
        {
            var known = context.State.Names.Where(name => name.Id is not null).Select(context.Refs.Of).ToList();
            return "it names somebody CasaZen does not know. "
                + (known.Count > 0 ? $"The only references are {string.Join(", ", known)}. " : "The person named nobody. ")
                + "Take any other identifier from what a function gives";
        }

        private string FunctionsLike(string problem)
        {
            if (!problem.StartsWith($"{AgentScriptAnalyzer.FunctionNotDeclared}:", StringComparison.Ordinal))
                return string.Empty;

            var name = problem.Split(':', '@')[1];
            var area = name.StartsWith($"{AgentScriptFunctions.RootObject}.", StringComparison.Ordinal) ? name.Split('.')[1] : name.Split('.')[0];
            var there = context.Abilities.Tools.Select(tool => tool.Name).Where(tool => AgentScriptFunctions.ToJavaScript(tool).Split('.')[0] == area)
                .Select(tool => $"{AgentScriptFunctions.RootObject}.{AgentScriptFunctions.ToJavaScript(tool)}").ToList();
            return there.Count > 0 ? $". It does not exist. In {area} there are only {string.Join(", ", there)}" : ". It does not exist: use only the functions listed above";
        }

        private AgentFlowStep? TargetOf(AgentFlowStep step, PlanStep planned, string path)
        {
            var targets = context.Abilities.Targets[step.Kind];
            return targets.FirstOrDefault(target => string.Equals(target.Target, planned.Target?.Trim(), StringComparison.Ordinal)) is { } found
                ? step with { Target = found.Target, Input = InputOf(planned) }
                : Problem(IsAFunction(planned.Target) ? "target.is_a_function" : "target.unknown", $"{path}.target", WhichTargets(planned.Target, targets));
        }

        private bool IsAFunction(string? written) => context.Abilities.Find(BuilderPlanRepair.Known(written ?? string.Empty, context.Abilities.Vocabulary.Tools)) is not null;

        private string WhichTargets(string? written, IReadOnlyList<AgentStepTarget> targets)
        {
            var there = $"The targets of this kind are only {string.Join(", ", targets.Select(target => target.Target))}";
            return context.Abilities.Find(BuilderPlanRepair.Known(written ?? string.Empty, context.Abilities.Vocabulary.Tools)) is { } tool
                ? $"\"{written}\" is a function and not a target. Call it in a step with kind script, with casazen.{AgentScriptFunctions.ToJavaScript(tool.Name)}({{{NamesOf(tool)}}}). {there}"
                : $"\"{written}\" is not one of the targets. {there}. If none of them is the job, use another kind of step";
        }

        private static string NamesOf(AgentToolDescriptor tool) =>
            BuilderNeeds.Properties(tool) is { ValueKind: JsonValueKind.Object } properties ? string.Join(", ", properties.EnumerateObject().Select(property => property.Name)) : string.Empty;

        private AgentFlowStep? RoutineOf(AgentFlowStep step, PlanStep planned, string path)
        {
            if (planned.ExistingRoutine is { Length: > 0 } reference)
            {
                if (context.Refs.Routine(reference) is not { } known)
                    return Problem("routine.unknown", $"{path}.existingRoutine", $"\"{reference}\" is not one of the routines");
                _linked.Add(known.Name);
                return step with { Routine = known.Id.ToString("D"), Name = step.Name ?? new AgentFlowText(known.Name, known.Name) };
            }

            if (planned.Routine is not { ValueKind: JsonValueKind.Object } written)
                return Problem("routine.invalid", $"{path}.routine", "a routine needs name, summary, event and actions");
            if (RoutineProposalPrompt.Read(written, context.Abilities.Routine!) is not { } routine)
                return Problem("routine.invalid", $"{path}.routine", RoutineProposalPrompt.WhyNot(written, context.Abilities.Routine!));
            if (RoutineProposalService.CheckInLinkDaysOf(routine, checkInLinkDays) is { } days)
                return Problem("routine.link_too_early", $"{path}.routine", $"the link of the online check-in lasts {days} days and would be over at the arrival. Send it fewer than {days} days before");

            routine = routine with
            {
                Summary = context.Refs.InText(routine.Summary) ?? routine.Name,
                Conditions = routine.Conditions with { PropertyName = null },
                Actions = [.. routine.Actions.Select(action => action with { Text = context.Refs.InText(action.Text), Message = action.Message is { } message ? message with { Body = context.Refs.InText(message.Body)! } : null })],
            };
            _routines.Add(new AgentRoutineDraft(step.Key, routine) { Replaces = plan.Steps!.Count == 1 ? changed?.Flow.RoutineId : null });

            // The identifier is not there yet: the routine is created, switched off, when the flow is tried.
            return step with { Routine = Guid.Empty.ToString("D"), Name = step.Name ?? new AgentFlowText(routine.Name, routine.Name) };
        }

        private static List<string> InputOf(PlanStep planned) =>
            [.. (planned.Input ?? []).Select(key => key.Trim() == AgentWebhookFields.OutputKey ? AgentWebhookFields.OutputKey : KeyOf(key)).Distinct(StringComparer.Ordinal)];

        private List<string>? ToolsOf(PlanStep planned, string path)
        {
            var tools = (planned.Tools ?? []).Distinct(StringComparer.Ordinal).ToList();
            foreach (var name in tools.Where(name => context.Abilities.Find(name) is null))
            {
                if (context.Abilities.Blocked.FirstOrDefault(blocked => blocked.Tool.Name == name) is { } blocked)
                    Blocked ??= blocked;
                else
                    problems.Add(new BuilderProblem("function.unknown", $"{path}.tools", $"the function \"{name}\" does not exist"));
            }

            return tools.TrueForAll(name => context.Abilities.Find(name) is not null) ? tools : null;
        }

        private AgentFlowText? NameOf(PlanStep planned)
        {
            // One title, in the language of the person: a second one in every step would cost more tokens than it is read.
            return Cut(context.Refs.InText(planned.Title), AgentFlowDefinitionValidator.MaxNameLength) is { } title ? new AgentFlowText(title, title) : null;
        }

        private AgentFlowStep? Problem(string code, string at, string text)
        {
            problems.Add(new BuilderProblem(code, at, text));
            return null;
        }
    }
}
