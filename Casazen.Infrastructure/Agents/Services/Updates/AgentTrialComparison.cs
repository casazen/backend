using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Updates;

/// <summary>The cases of a trial with what the scripts would have done in them.</summary>
public sealed record AgentTrialEvidence(AgentTrial Trial, IReadOnlyList<AgentTrialWrite> Writes, IReadOnlyList<AgentTrialRun> Runs);

/// <summary>Decides whether the next version of a flow does the work of the one in use. When in doubt the answer is no.</summary>
public static class AgentTrialComparison
{
    private static readonly string[] BrokenCodes = ["tool.", "script.", "ai.", "run.", "limit.", "loop.", "step."];

    private static readonly HashSet<string> QuestionCodes = new(StringComparer.Ordinal) { AgentReasons.ToolNeedsConfirmation, AgentReasons.AiAsksPerson, AgentReasons.StepsDone };

    /// <summary>The case ended in a way no person chose: an error, or a step that gave up.</summary>
    public static bool IsBroken(AgentTrialCase tried)
    {
        ArgumentNullException.ThrowIfNull(tried);
        return tried.Outcome == AgentTrialOutcome.Fail
               || (tried.Outcome == AgentTrialOutcome.Ask && !QuestionCodes.Contains(tried.ReasonCode) && BrokenCodes.Any(code => tried.ReasonCode.StartsWith(code, StringComparison.Ordinal)));
    }

    /// <param name="before">The trial of the version in use; <c>null</c> when it cannot be tried.</param>
    /// <returns>Where the two versions part, as codes without data; empty when the new one is fine.</returns>
    public static IReadOnlyList<string> Problems(AgentTrialEvidence? before, AgentTrialEvidence after)
    {
        ArgumentNullException.ThrowIfNull(after);

        var known = before?.Trial.Cases.ToDictionary(tried => tried.Subject.Id) ?? [];
        var problems = new List<string>();
        foreach (var now in after.Trial.Cases)
        {
            var then = known.GetValueOrDefault(now.Subject.Id);
            if (IsBroken(now) && (then is null || then.Outcome != now.Outcome || then.ReasonCode != now.ReasonCode || then.StepKey != now.StepKey))
                problems.Add($"case:{now.ReasonCode}");
            else if (then is { Outcome: AgentTrialOutcome.Ask } && !IsBroken(then) && now.Outcome == AgentTrialOutcome.Ok)
                problems.Add($"question:{then.ReasonCode}");
        }

        return problems;
    }

    /// <summary>The same actions on the same cases: as many, in the same order, with the same amounts, people and values.</summary>
    /// <param name="replacements">The functions that got another name, by the name they had.</param>
    /// <param name="defaults">The values the new version of the functions takes when nobody chooses.</param>
    public static IReadOnlyList<string> Differences(AgentTrialEvidence before, AgentTrialEvidence after, IReadOnlyDictionary<string, string> replacements, IReadOnlySet<string> defaults)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(replacements);
        ArgumentNullException.ThrowIfNull(defaults);

        var then = before.Writes.ToLookup(write => write.SubjectId);
        var now = after.Writes.ToLookup(write => write.SubjectId);
        var problems = new List<string>();
        foreach (var subject in after.Trial.Cases.Select(tried => tried.Subject.Id))
        {
            var (old, fresh) = (then[subject].ToList(), now[subject].ToList());
            if (old.Count != fresh.Count)
                problems.Add("writes");
            else
                problems.AddRange(old.Zip(fresh).Select(pair => Difference(pair.First, pair.Second, replacements, defaults)).OfType<string>());
        }

        return [.. problems.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Code nobody at CasaZen has read is worth only what the trial shows: each script written again has to reach its end at least once, and to give back what the old one gave on the
    /// same case.
    /// </summary>
    public static IReadOnlyList<string> Unproved(AgentTrialEvidence? before, AgentTrialEvidence after, IReadOnlyList<string> rewritten)
    {
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(rewritten);

        var problems = new List<string>();
        foreach (var step in rewritten)
        {
            var now = after.Runs.Where(run => run.StepKey == step).ToList();
            var then = (before?.Runs ?? []).Where(run => run.StepKey == step).ToLookup(run => run.SubjectId);
            if (now.Count == 0)
                problems.Add($"not_run:{step}");
            else if (!now.GroupBy(run => run.SubjectId).All(runs => runs.Select(run => TextOf(run.Output)).SequenceEqual(then[runs.Key].Select(run => TextOf(run.Output)), StringComparer.Ordinal)))
                problems.Add($"output:{step}");
        }

        return problems;
    }

    private static string TextOf(JsonElement? output) => output is { } value ? AgentJson.Fingerprint(string.Empty, value) : string.Empty;

    private static string? Difference(AgentTrialWrite before, AgentTrialWrite after, IReadOnlyDictionary<string, string> replacements, IReadOnlySet<string> defaults)
    {
        if (before.StepKey != after.StepKey || replacements.GetValueOrDefault(before.Tool, before.Tool) != after.Tool)
            return "tool";
        if (before.Request?.Amount != after.Request?.Amount || !string.Equals(before.Request?.Currency, after.Request?.Currency, StringComparison.OrdinalIgnoreCase))
            return "amount";

        var facts = after.Request?.Facts;
        if (before.Request?.Facts.Any(fact => facts is null || !facts.TryGetValue(fact.Key, out var same) || same != fact.Value) == true)
            return "facts";

        var (then, now) = (Values(before.Input), Values(after.Input));
        return then.IsSubsetOf(now) && now.All(value => then.Contains(value) || defaults.Contains(value)) ? null : "values";
    }

    private static HashSet<string> Values(JsonElement input)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        Read(input);
        return found;

        void Read(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var member in value.EnumerateObject())
                        Read(member.Value);
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray())
                        Read(item);
                    break;
                case JsonValueKind.String:
                    found.Add(value.GetString()!);
                    break;
                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    found.Add(value.GetRawText());
                    break;
            }
        }
    }
}
