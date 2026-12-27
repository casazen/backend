using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// Puts right what the model wrote where there is only one way to understand it, so that a slip in a name is not paid with another call. What is a choice is never made here: a step
/// that spends without asking, an amount nobody said and a function that does not exist still go back to the model.
/// </summary>
internal static partial class BuilderPlanRepair
{
    /// <param name="before">What the flow is written over: the draft, the flow that is on, the ready one.</param>
    public static PlanAnswer Of(PlanAnswer plan, BuilderAbilities abilities, AgentFlowDefinition? before)
    {
        // Who changes only the name, the houses or the amount leaves the steps out: they stay as they are.
        var steps = plan.Steps is { Count: > 0 } written ? written : before?.Steps.Select(step => new PlanStep { Key = step.Key, Keep = true }).ToList();
        return plan with
        {
            Starts = plan.Starts?.Select(start => start.Event is { } name ? start with { Event = Known(name, abilities.Vocabulary.Events) } : start).ToList(),
            Checks = plan.Checks?.Select(check => Known(check, abilities.Vocabulary.Checks)).ToList(),
            Steps = steps is null ? null : InOrder(SentOn([.. steps.Select(step => StepOf(step, abilities, before))])),
        };
    }

    // «If the check says no, do this»: the model wrote it as work sent back to a step that comes after, which no flow can do. That step runs when this one says no.
    private static List<PlanStep> SentOn(List<PlanStep> steps)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not { Keep: not true, OnReject: { } back } step)
                continue;

            var at = steps.FindIndex(other => other.Key.Trim() == back.To.Trim());
            if (at < 0 || at == i || steps[at] is not { Keep: not true, When: null } next || !Follows(steps, next, step.Key) || Follows(steps, step, next.Key))
                continue;

            steps[i] = step with { OnReject = null };
            steps[at] = next with { When = $"step.{step.Key.Trim()}.rejected" };
        }

        return steps;
    }

    /// <summary>
    /// The first plan with what the correction changes. An amount nobody said, a flow and a question that cannot be there are put right by leaving them out; any other member the
    /// correction forgets is still the wrong one, and does not become «everywhere» or «always» without a word.
    /// </summary>
    public static PlanAnswer Join(PlanAnswer first, PlanAnswer corrected, IReadOnlyList<BuilderProblem> problems)
    {
        bool IsWrong(string member) => problems.Any(problem => problem.Path == member);

        return corrected with
        {
            Relation = corrected.Relation ?? (IsWrong("relation") ? null : first.Relation),
            Flow = corrected.Flow ?? (IsWrong("flow") || IsWrong("relation") ? null : first.Flow),
            Question = corrected.Question ?? (IsWrong("question") || IsWrong("relation") ? null : first.Question),
            Before = corrected.Before ?? first.Before,
            After = corrected.After ?? first.After,
            Name = corrected.Name ?? first.Name,
            Goal = corrected.Goal ?? first.Goal,
            Words = corrected.Words ?? first.Words,
            Ready = corrected.Ready ?? (IsWrong("ready") ? null : first.Ready),
            Houses = corrected.Houses ?? first.Houses,
            MaxAmount = corrected.MaxAmount ?? (IsWrong("maxAmount") ? null : first.MaxAmount),
            Starts = corrected.Starts ?? first.Starts,
            Checks = corrected.Checks ?? first.Checks,
            Ask = corrected.Ask ?? first.Ask,
            Deadline = corrected.Deadline ?? first.Deadline,
            Steps = corrected.Steps is { Count: > 0 } steps ? WithTheOnesBefore([.. steps.Select(step => Written(step, first.Steps))], first.Steps, problems) : first.Steps,
        };
    }

    /// <summary>The plan of a model that was asked twice why it wants an agent and did not say it: the flow is still good, and the person reads that no reason was given.</summary>
    public static PlanAnswer WithoutReasons(PlanAnswer plan) => plan with
    {
        Steps = plan.Steps?.Select(step => string.IsNullOrWhiteSpace(step.Why) && string.Equals(step.Kind, nameof(AgentStepKind.Agent), StringComparison.OrdinalIgnoreCase)
            ? step with { Why = AgentBuilderTexts.Of("AgentWhyNotSaid") }
            : step).ToList(),
    };

    /// <summary>
    /// «Vorrei sapere appena confermano»: a routine that starts there and alerts, written without its body even after being told what goes in it. The start and the only action are
    /// known, so the body is too. A number in the request is a limit the body would lose, and what is for somebody else is not an alert to who asked.
    /// </summary>
    public static PlanAnswer? AsAlert(PlanAnswer plan, string said)
    {
        if (plan is not { Steps: [{ Routine: null, ExistingRoutine: null, Keep: not true } step], Starts: [{ Kind: AgentTriggerKind.Event, Event: { } start }], Cannot: null, Question: null }
            || !string.Equals(step.Kind, nameof(AgentStepKind.Routine), StringComparison.OrdinalIgnoreCase)
            || (plan.Words ?? plan.Goal) is not { Length: > 0 } summary || said.Any(char.IsDigit) || !AsksToBeTold().IsMatch(said) || ForSomebodyElse().IsMatch(said))
        {
            return null;
        }

        var body = new { name = plan.Name ?? step.Title ?? summary, summary, @event = start, actions = new[] { new { type = nameof(RoutineActionType.NotifyTeam) } } };
        return plan with { Starts = null, Checks = null, Steps = [step with { After = null, When = null, Routine = AgentJson.ToElement(body) }] };
    }

    [GeneratedRegex(
        @"\b(?:avvis(?:a|ate|are|ar)?(?:mi|ci)|avvert(?:i|ite|ir|ire)?(?:mi|ci)|notific(?:a|ar)(?:mi|ci)|avvisat[oaie]|fa(?:mmi|cci|temi|teci) sapere|(?:vorrei|voglio|vogliamo|vorremmo) (?:sapere|saperlo)|di(?:mmi|cci|mmelo)"
        + @"|(?:let|tell|notify|alert|warn) (?:me|us)|(?:i|we)(?:'d| would)? (?:want|like) to know|be (?:told|notified|alerted))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AsksToBeTold();

    [GeneratedRegex(
        @"\b(?:(?:avvis|avvert|scriv|mand|invi|chied)\w*(?<!mi|ci)|tell|notify|write|send|ask)\s+(?:(?!(?:quando|appena|se|when|if|as|once)\b)\w+(?:\s+|['’]\s*)){0,4}?(?:ospit\w*|client\w*|proprietar\w*|fornitor\w*|guests?|owners?|suppliers?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForSomebodyElse();

    // A correction that writes only the step that changes leaves out the ones it comes after: they were right, and they are still there.
    private static List<PlanStep> WithTheOnesBefore(List<PlanStep> steps, IReadOnlyList<PlanStep>? first, IReadOnlyList<BuilderProblem> problems)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            foreach (var key in steps[i].After ?? [])
            {
                var at = first?.ToList().FindIndex(step => step.Key == key) ?? -1;
                if (at < 0 || steps.Exists(step => step.Key == key) || problems.Any(problem => problem.Path.StartsWith($"steps[{at.ToString(CultureInfo.InvariantCulture)}]", StringComparison.Ordinal)))
                    continue;

                steps.Insert(i, first![at]);
                i = -1;
                break;
            }
        }

        return steps;
    }

    private static PlanStep Written(PlanStep step, IReadOnlyList<PlanStep>? first) =>
        (step.Keep == true || IsOnlyNamed(step)) && first?.FirstOrDefault(other => other.Key == step.Key) is { } written
            ? written with { After = step.After ?? written.After, When = step.When ?? written.When }
            : step;

    private static PlanStep StepOf(PlanStep step, BuilderAbilities abilities, AgentFlowDefinition? before)
    {
        if (before?.Find(step.Key.Trim()) is not null && (step.Keep == true || IsOnlyNamed(step)))
            return step with { Keep = true };

        var tools = step.Tools?.Select(name => ToolOf(name, abilities)).Distinct(StringComparer.Ordinal).ToList();
        step = step with { Kind = KindOfTarget(step, abilities) ?? step.Kind ?? KindOf(step, abilities), Checks = step.Checks?.Select(check => Known(check, abilities.Vocabulary.Checks)).ToList() };
        // What a script calls is read in its code: a list next to it that says something else would only be refused.
        if (step.Code is { } code && BuilderScriptCalls.Of(code, abilities) is { Count: > 0 } called)
            tools = called;
        return step with
        {
            Tools = tools,
            Skills = step.Skills?.Select(skill => Known(skill, abilities.Vocabulary.Skills)).Where(skill => abilities.Vocabulary.Skills.Contains(skill)).ToList(),
            Explanation = step.Code is null || !string.IsNullOrWhiteSpace(step.Explanation) ? step.Explanation : step.Title,
        };
    }

    private static bool IsOnlyNamed(PlanStep step) => step is { Kind: null, Code: null, Routine: null, ExistingRoutine: null, Target: null, Tools: null, Checks: null, Message: null };

    private static string ToolOf(string name, BuilderAbilities abilities) =>
        Known(name.StartsWith($"{AgentScriptFunctions.RootObject}.", StringComparison.Ordinal) ? name[(AgentScriptFunctions.RootObject.Length + 1)..] : name, abilities.Vocabulary.Tools);

    // A target is in one list only: it says which kind of step was meant better than the kind does.
    private static string? KindOfTarget(PlanStep step, BuilderAbilities abilities) =>
        step.Target?.Trim() is { Length: > 0 } target && Enum.TryParse<AgentStepKind>(step.Kind, ignoreCase: true, out var kind) && abilities.Targets.ContainsKey(kind)
        && abilities.Targets.Where(list => list.Value.Any(one => one.Target == target)).Select(list => list.Key).ToList() is [var only]
            ? only.ToString().ToLowerInvariant()
            : null;

    private static string? KindOf(PlanStep step, BuilderAbilities abilities)
    {
        if (!string.IsNullOrWhiteSpace(step.Code))
            return Of(AgentStepKind.Script);
        if (step.Routine is not null || !string.IsNullOrWhiteSpace(step.ExistingRoutine))
            return Of(AgentStepKind.Routine);
        if (step.Target is { } target && abilities.Targets.Where(kind => kind.Value.Any(one => one.Target == target.Trim())).Select(kind => kind.Key).ToList() is [var only])
            return Of(only);
        if (step.Checks is { Count: > 0 })
            return Of(AgentStepKind.Check);
        if (step.Tools is { Count: > 0 })
            return Of(AgentStepKind.Agent);
        return string.IsNullOrWhiteSpace(step.Message) ? null : Of(AgentStepKind.Confirm);

        static string Of(AgentStepKind kind) => kind.ToString().ToLowerInvariant();
    }

    // A step that is not there cannot be waited for: the one before takes its place, so that nothing starts sooner than it was written. Work sent back to nobody simply stops.
    private static PlanStep Connected(PlanStep step, int at, List<PlanStep> steps)
    {
        bool IsThere(string key) => steps.Exists(other => other.Key.Trim() == key.Trim()) && key.Trim() != step.Key.Trim();

        if (step.After is { } after && !after.All(IsThere))
            step = step with { After = [.. after.Where(IsThere).Concat(at > 0 ? [steps[at - 1].Key] : []).Distinct(StringComparer.Ordinal)] };
        return step.OnReject is { } back && !IsThere(back.To) ? step with { OnReject = null } : step;
    }

    // A step that reads or waits for another one comes after it, even when the model says it only in one of the two places.
    private static List<PlanStep> InOrder(List<PlanStep> steps)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].Keep == true)
                continue;

            var step = steps[i] = Connected(steps[i], i, steps);
            var named = (step.Input ?? []).Select(key => key.Trim());
            if (step.When is { } when && AgentFlowCondition.Parse(when.Trim()).StepKey is { } awaited)
                named = named.Append(awaited);
            var missing = named.Distinct(StringComparer.Ordinal).Where(key => steps.FindIndex(other => other.Key == key) is var at and >= 0 && at < i && !Follows(steps, step, key)).ToList();
            if (missing.Count > 0)
                steps[i] = step with { After = [.. step.After ?? [], .. missing] };
        }

        return steps;
    }

    private static bool Follows(List<PlanStep> steps, PlanStep step, string key)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(step.After ?? []);
        while (queue.TryDequeue(out var current))
        {
            if (current == key)
                return true;
            if (seen.Add(current) && steps.Find(other => other.Key == current) is { After: { } before })
                before.ToList().ForEach(queue.Enqueue);
        }

        return false;
    }

    /// <summary>«cleaning.findWindow» and «Cleaning.Find_Window» are the same name, when only one of the known ones reads like that.</summary>
    internal static string Known(string name, IReadOnlyCollection<string> known)
    {
        var written = name.Trim();
        return known.Contains(written) || known.Where(other => Letters(other) == Letters(written)).ToList() is not [var only] ? written : only;
    }

    private static string Letters(string name) => new([.. name.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant)]);
}
