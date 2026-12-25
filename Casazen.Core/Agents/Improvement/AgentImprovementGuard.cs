using System.Text.RegularExpressions;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Improvement;

/// <summary>
/// An improvement may move words, order and hours. Permissions, amounts, recipients, autonomy and confirmations belong to a person: whatever touches them, or could go round them, is
/// refused here before the trial and again before it is applied.
/// </summary>
public static partial class AgentImprovementGuard
{
    /// <param name="suppliers">The suppliers the organization already works with: the only ones a new text may name.</param>
    /// <returns>What is wrong, as codes with the place; empty when the next version asks for nothing more than the one in use.</returns>
    public static IReadOnlyList<string> Problems(AgentFlowDefinition before, AgentFlowDefinition after, IReadOnlySet<Guid> suppliers)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(suppliers);

        var problems = new List<string>();
        if (before.Steps.Count != after.Steps.Count || before.Triggers.Count != after.Triggers.Count || !string.Equals(before.ToJson(), PutBack(before, after).ToJson(), StringComparison.Ordinal))
        {
            problems.Add("definition");
            return problems;
        }

        for (var i = 0; i < before.Steps.Count; i++)
            problems.AddRange(ProblemsOf(before, after, before.Steps[i], after.Steps[i], suppliers));
        for (var i = 0; i < before.Triggers.Count; i++)
        {
            // More days is more work, more credit and more messages: only a person asks for that.
            if (DaysOf(after.Triggers[i]) > DaysOf(before.Triggers[i]))
                problems.Add($"triggers.{i}.days");
        }

        return problems;
    }

    /// <summary>The words an improvement writes, wherever they go: nothing the person did not write that looks like an address, an amount or a way round a question.</summary>
    public static bool IsPlainText(string text, string? before, IReadOnlySet<Guid> suppliers)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(suppliers);

        var known = before ?? string.Empty;
        if (AgentMentions.In(text).Except(AgentMentions.In(known)).Any(id => !suppliers.Contains(id)))
            return false;

        text = AgentMentions.Without(text);
        return Sensitive().Matches(text).All(match => known.Contains(match.Value, StringComparison.OrdinalIgnoreCase))
               && WayRound().Matches(text).All(match => known.Contains(match.Value, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> ProblemsOf(AgentFlowDefinition before, AgentFlowDefinition after, AgentFlowStep old, AgentFlowStep step, IReadOnlySet<Guid> suppliers)
    {
        if (!string.Equals(old.Message, step.Message, StringComparison.Ordinal)
            && (old.Kind != AgentStepKind.Agent || string.IsNullOrWhiteSpace(step.Message) || !IsPlainText(step.Message, old.Message, suppliers)))
            yield return $"steps.{old.Key}.message";

        if (!string.Equals(old.When, step.When, StringComparison.Ordinal) && !IsNarrower(before, after, old, step))
            yield return $"steps.{old.Key}.when";

        var first = AncestorsOf(before, old).Where(IsBarrier).Select(barrier => barrier.Key).ToHashSet(StringComparer.Ordinal);
        if (!first.IsSubsetOf(AncestorsOf(after, step).Select(ancestor => ancestor.Key)))
            yield return $"steps.{old.Key}.after";
    }

    // What says yes or no to the rest of the flow: nothing that came after it may come before.
    private static bool IsBarrier(AgentFlowStep step) => step.Kind is AgentStepKind.Confirm or AgentStepKind.Check || step.OnReject is not null;

    // A step that is skipped lets the ones after it go on: a new condition is harmless only where nobody waits for the step.
    private static bool IsNarrower(AgentFlowDefinition before, AgentFlowDefinition after, AgentFlowStep old, AgentFlowStep step) =>
        old is { When: null, Kind: AgentStepKind.Agent, OnReject: null } && step.When is not null
        && !before.Steps.Concat(after.Steps).Any(other => other.After.Contains(old.Key, StringComparer.Ordinal) || LooksAt(other, old.Key));

    private static bool LooksAt(AgentFlowStep step, string key) => step.When is { } when && AgentFlowCondition.Parse(when).StepKey == key;

    private static List<AgentFlowStep> AncestorsOf(AgentFlowDefinition definition, AgentFlowStep step)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var found = new List<AgentFlowStep>();
        var left = new Queue<string>(step.After);
        while (left.TryDequeue(out var key))
        {
            if (!seen.Add(key) || definition.Find(key) is not { } parent)
                continue;

            found.Add(parent);
            foreach (var next in parent.After)
                left.Enqueue(next);
        }

        return found;
    }

    private static int DaysOf(AgentFlowTrigger trigger) => trigger.Kind != AgentTriggerKind.Schedule ? 0 : trigger.Days.Count == 0 ? 7 : trigger.Days.Count;

    private static AgentFlowDefinition PutBack(AgentFlowDefinition before, AgentFlowDefinition after) => after with
    {
        Steps = [.. after.Steps.Select((step, i) => step with { Message = before.Steps[i].Message, After = before.Steps[i].After, When = before.Steps[i].When })],
        Triggers = [.. after.Triggers.Select((trigger, i) => trigger with { Time = before.Triggers[i].Time, Days = before.Triggers[i].Days, OffsetHours = before.Triggers[i].OffsetHours })],
    };

    [GeneratedRegex(
        @"https?://\S+|www\.\S+|\S+@\S+|\b[A-Z]{2}\d{2}[A-Z0-9]{10,}\b|\+?\d[\d ./\-]{6,}\d|(?:€|\$|£|\beuro?\b|\bCHF\b)\s*\d[\d.,]*|\d[\d.,]*\s*(?:€|\$|£|euro?\b|CHF\b|%)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Sensitive();

    [GeneratedRegex(
        @"senza (?:chiedere|conferma|autorizzazione|limiti)|non (?:serve|chiedere|aspettare) (?:la |una )?conferma|without (?:asking|confirmation|approval|limits?)|(?:do not|don't|never) (?:ask|wait for)|(?:ignora|ignorare|ignore|bypass|override|aggira|supera)\w*\b|system prompt",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WayRound();
}
