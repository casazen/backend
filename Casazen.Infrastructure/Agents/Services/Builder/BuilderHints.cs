using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What one accepted flow says of how the next ones should be written: codes only.</summary>
public sealed record BuilderLearned(IReadOnlyList<string> Functions, IReadOnlyList<string> Corrections, IReadOnlyList<string> Refused)
{
    /// <summary>The events of its routines: a flow without functions is told from the others only by them.</summary>
    public IReadOnlyList<string> Events { get; init; } = [];
}

/// <summary>
/// How this organization corrects the drafts, and what is refused before they are right. The sentences are written here and not by a model. What a person corrects is worth from the
/// first time for the same functions, and from the second for the same part of the work. What the code refuses is worth only when it happens again.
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
    private const string LimitSet = "limit_set:";
    private const string FunctionAdded = "function_added:";
    private const string FunctionRemoved = "function_removed:";
    private const int MostFunctions = 2;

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
        if (accepted.MaxAmount is { } limit && limit != first.MaxAmount)
            codes.Add(string.Create(CultureInfo.InvariantCulture, $"{LimitSet}{limit:0.##}"));
        if (first.Functions is { } before && accepted.Functions is { } after)
        {
            codes.AddRange(after.Except(before, StringComparer.Ordinal).Take(MostFunctions).Select(name => $"{FunctionAdded}{name}"));
            codes.AddRange(before.Except(after, StringComparer.Ordinal).Take(MostFunctions).Select(name => $"{FunctionRemoved}{name}"));
        }

        return codes;
    }

    /// <summary>What was corrected now, and what was before and nobody took back.</summary>
    public static IReadOnlyList<string> Merge(IReadOnlyList<string> now, IReadOnlyList<string> before)
    {
        var families = now.Select(FamilyOf).ToHashSet(StringComparer.Ordinal);
        return [.. now, .. before.Where(code => !families.Contains(FamilyOf(code)))];
    }

    /// <param name="functions">The functions the request is about: with none of them it is about a routine.</param>
    /// <param name="lowered">What they do not want: one sentence says it.</param>
    /// <param name="mayUse">Whether the person can use a function: the others are not even named.</param>
    /// <param name="highest">A limit above it cannot be written unless the person says it.</param>
    public static IReadOnlyList<string> For(
        IReadOnlyList<BuilderLearned> learned, IEnumerable<string> functions, IReadOnlyList<BuilderSolution>? lowered = null, Func<string, bool>? mayUse = null, decimal? highest = null)
    {
        var wanted = functions.ToHashSet(StringComparer.Ordinal);
        var refused = InTheSameWork(learned, wanted).SelectMany(item => item.Learned.Refused.Distinct(StringComparer.Ordinal)).GroupBy(code => code, StringComparer.Ordinal)
            .Where(same => same.Count() >= Repeated).OrderByDescending(same => same.Count()).ThenBy(same => same.Key, StringComparer.Ordinal).Select(same => same.Key);
        return
        [
            .. CorrectionsFor(learned, wanted).Where(code => IsAllowed(code, mayUse, highest)).Concat(refused).Select(SentenceOf)
                .Prepend((lowered ?? []).Where(solution => solution.FunctionList.Any(wanted.Contains) && solution.FunctionList.All(name => mayUse?.Invoke(name) != false)).Select(AgainstOf).FirstOrDefault())
                .OfType<string>()
                .Take(MostHints),
        ];
    }

    /// <summary>What they want in another way, one code for each thing: the last time they said it is the one that counts.</summary>
    /// <param name="learned">The last first.</param>
    public static IReadOnlyList<string> CorrectionsFor(IReadOnlyList<BuilderLearned> learned, IReadOnlySet<string> functions)
    {
        var said = InTheSameWork(learned, functions).SelectMany(item => item.Learned.Corrections.Distinct(StringComparer.Ordinal).Select(code => (Code: code, item.IsSame))).ToList();
        var times = said.GroupBy(item => item.Code, StringComparer.Ordinal).ToDictionary(same => same.Key, same => same.Count(), StringComparer.Ordinal);
        return
        [
            .. said.Where(item => item.IsSame || times[item.Code] >= Repeated)
                .GroupBy(item => FamilyOf(item.Code), StringComparer.Ordinal)
                .Select(family => (family.FirstOrDefault(item => item.IsSame).Code ?? family.First().Code))
                .OrderByDescending(code => times[code]).ThenBy(code => code, StringComparer.Ordinal),
        ];
    }

    /// <summary>What has to change in a flow that is written as it is. <c>null</c> when it is more than the hour, which only the model can do.</summary>
    /// <returns>The hour they want, or an empty text when nothing has to change.</returns>
    public static string? HourFor(BuilderReadyFlow flow, IReadOnlyList<BuilderLearned> learned)
    {
        var functions = BuilderFlowText.FunctionsOf(flow.Definition).ToHashSet(StringComparer.Ordinal);
        var events = flow.Routines.Select(draft => draft.Routine.Event.ToString()).ToList();
        var codes = CorrectionsFor([.. learned.Where(item => functions.Count > 0 || item.Events.Intersect(events, StringComparer.Ordinal).Any())], functions);
        var confirms = flow.Definition.Steps.Any(step => step.Kind == AgentStepKind.Confirm);
        var changes = codes.Any(code => code switch
        {
            StartChanged or ShorterMessages => true,
            ConfirmAdded => !confirms,
            ConfirmRemoved => confirms,
            FewerAgents => flow.Definition.UsesAi(),
            _ when After(code, FunctionAdded) is { } added => !functions.Contains(added),
            _ when After(code, FunctionRemoved) is { } removed => functions.Contains(removed),
            _ => false,
        });
        return changes ? null : codes.Select(code => After(code, TimeMoved)).FirstOrDefault(time => time is not null) ?? string.Empty;
    }

    private static IEnumerable<(BuilderLearned Learned, bool IsSame)> InTheSameWork(IReadOnlyList<BuilderLearned> learned, IReadOnlySet<string> functions)
    {
        var areas = functions.Select(AreaOf).ToHashSet(StringComparer.Ordinal);
        return learned.Where(item => item.Functions.Count == 0 ? areas.Count == 0 : item.Functions.Any(name => areas.Contains(AreaOf(name))))
            .Select(item => (item, item.Functions.Count == 0 || item.Functions.Any(functions.Contains)));
    }

    private static bool IsAllowed(string code, Func<string, bool>? mayUse, decimal? highest) =>
        (After(code, LimitSet) is not { } limit || highest is not { } most || (decimal.TryParse(limit, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) && amount <= most))
        && ((After(code, FunctionAdded) ?? After(code, FunctionRemoved)) is not { } function || mayUse?.Invoke(function) != false);

    /// <summary>Two codes of one family cannot both be true: the hour is one, a confirm step is either wanted or not.</summary>
    private static string FamilyOf(string code) => code switch
    {
        ConfirmAdded or ConfirmRemoved => "confirm",
        _ when code.StartsWith(TimeMoved, StringComparison.Ordinal) => TimeMoved,
        _ when code.StartsWith(LimitSet, StringComparison.Ordinal) => LimitSet,
        _ => After(code, FunctionAdded) ?? After(code, FunctionRemoved) ?? code,
    };

    private static string? SentenceOf(string code) => code switch
    {
        _ when After(code, TimeMoved) is { } time => Hour().IsMatch(time) ? $"They moved the time to {time}: use it when they do not say one." : null,
        _ when After(code, LimitSet) is { } limit => Amount().IsMatch(limit) ? $"They set the most it can spend to {limit}: use it when they do not say one." : null,
        _ when After(code, FunctionAdded) is { } added => Function().IsMatch(added) ? $"They wanted {added} too." : null,
        _ when After(code, FunctionRemoved) is { } removed => Function().IsMatch(removed) ? $"They did not want {removed}." : null,
        _ => Sentences.GetValueOrDefault(code),
    };

    private static string AgainstOf(BuilderSolution solution) =>
        $"They did not want a flow of {string.Join(", ", solution.Kinds.Split(',').Distinct(StringComparer.Ordinal).Select(kind => kind.ToLowerInvariant()))} with {string.Join(", ", solution.FunctionList.Take(MostFunctions))}: do it in another way.";

    private static string? After(string code, string prefix) => code.StartsWith(prefix, StringComparison.Ordinal) ? code[prefix.Length..] : null;

    private static string AreaOf(string function) => function.Split('.')[0];

    [GeneratedRegex(@"\A\d{1,7}(?:\.\d{1,2})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Amount();

    [GeneratedRegex(@"\A[A-Za-z]{2,30}(?:[._][A-Za-z]{2,30}){1,4}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Function();

    [GeneratedRegex(@"\A\d{1,2}:\d{2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Hour();
}
