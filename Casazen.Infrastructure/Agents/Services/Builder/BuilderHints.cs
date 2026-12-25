using System.Text.RegularExpressions;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What one accepted flow says of how the next ones should be written: codes only.</summary>
public sealed record BuilderLearned(IReadOnlyList<string> Functions, IReadOnlyList<string> Corrections, IReadOnlyList<string> Refused);

/// <summary>
/// How this organization corrects the drafts, and what is refused before they are right. The sentences are written here and not by a model: a few words, only when the same thing
/// happened more than once in the part of the work the request is about.
/// </summary>
internal static partial class BuilderHints
{
    public const int MostHints = 3;

    private const int Repeated = 2;
    private const int MuchShorter = 3;
    private const string FewerAgents = "fewer_agents";
    private const string ConfirmAdded = "confirm_added";
    private const string ConfirmRemoved = "confirm_removed";
    private const string FewerSteps = "fewer_steps";
    private const string StartChanged = "start_changed";
    private const string ShorterMessages = "shorter_messages";
    private const string TimeMoved = "time_moved:";

    private static readonly Dictionary<string, string> Sentences = new(StringComparer.Ordinal)
    {
        [FewerAgents] = "They took agents out of the drafts: use one only when no other kind of step can do it.",
        [ConfirmAdded] = "They wanted a confirm step that was not there: ask before what is sent or written.",
        [ConfirmRemoved] = "They took confirm steps out: ask only where they say so.",
        [FewerSteps] = "They took steps out of the drafts: write the fewest that do the job.",
        [StartChanged] = "They changed the moment of the start: take it from their words.",
        [ShorterMessages] = "They made the messages much shorter: two sentences are enough.",
        [BuilderProblem.WhyMissing] = "An agent without why is refused.",
        [BuilderProblem.NotDescribed] = "Pass to a function only what is described here.",
        [BuilderProblem.CanBePrepared] = "What needs their yes can always be prepared: do not answer cannot for it.",
        ["function.unknown"] = "Use only the names of the functions written here.",
        ["amount.not_said"] = "Never write an amount they did not say.",
        ["script.names_unknown"] = "In code write only references that are in known.",
        ["step.spends_without_yes"] = "What spends money comes after a confirm step.",
        ["routine.not_alone"] = "A routine is the only step of its flow.",
        ["routine.link_too_early"] = "The check-in link lasts a few days: do not send it earlier.",
    };

    public static IReadOnlyList<string> Between(AgentDraftShape first, AgentDraftShape accepted)
    {
        var codes = new List<string>();
        if (accepted.Agents < first.Agents)
            codes.Add(FewerAgents);
        if (accepted.Confirms != first.Confirms)
            codes.Add(accepted.Confirms > first.Confirms ? ConfirmAdded : ConfirmRemoved);
        if (accepted.Steps < first.Steps && codes.Count == 0)
            codes.Add(FewerSteps);
        if (accepted.Starts != first.Starts)
            codes.Add(StartChanged);
        else if (accepted.Time != first.Time && accepted.Time is { } time && Hour().IsMatch(time))
            codes.Add($"{TimeMoved}{time}");
        if (accepted.MessageLength > 0 && accepted.MessageLength * MuchShorter <= first.MessageLength * (MuchShorter - 1))
            codes.Add(ShorterMessages);
        return codes;
    }

    /// <param name="functions">The functions the request is about: with none of them it is about a routine.</param>
    public static IReadOnlyList<string> For(IReadOnlyList<BuilderLearned> learned, IEnumerable<string> functions)
    {
        var areas = functions.Select(AreaOf).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. learned.Where(item => item.Functions.Count == 0 ? areas.Count == 0 : item.Functions.Any(name => areas.Contains(AreaOf(name))))
                .SelectMany(item => item.Corrections.Select(code => (Code: code, Mine: true)).Concat(item.Refused.Select(code => (Code: code, Mine: false))))
                .GroupBy(item => item)
                .Where(same => same.Count() >= Repeated)
                .OrderByDescending(same => same.Key.Mine).ThenByDescending(same => same.Count()).ThenBy(same => same.Key.Code, StringComparer.Ordinal)
                .Select(same => SentenceOf(same.Key.Code))
                .OfType<string>()
                .Take(MostHints),
        ];
    }

    private static string? SentenceOf(string code) =>
        code.StartsWith(TimeMoved, StringComparison.Ordinal) && Hour().IsMatch(code[TimeMoved.Length..])
            ? $"They moved the time to {code[TimeMoved.Length..]}: use it when they do not say one."
            : Sentences.GetValueOrDefault(code);

    private static string AreaOf(string function) => function.Split('.')[0];

    [GeneratedRegex(@"\A\d{1,2}:\d{2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Hour();
}
