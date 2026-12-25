using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Improvement;

/// <param name="Recognized">The cases, each one left out in turn, that a way written from the others would have done in the same way.</param>
public sealed record AgentLearnedWay(AgentStepWay Way, IReadOnlyList<bool> Recognized);

/// <summary>
/// Writes a way from the finished cases of a step, with no AI. Every value of every action has to come from the case, from an earlier answer, or be the same in all of them. A text the AI
/// wrote each time, one thing chosen among many or another order of the actions are decisions, and stay with the AI.
/// </summary>
public static partial class AgentWayLearner
{
    public const int MinCases = 5;
    public const int MinDays = 3;

    // Below this the AI would still do most of the cases, and nobody would notice the difference.
    private const double LeastRecognized = 0.6;

    private const int MostPlaces = 12;

    /// <param name="mayEnd">Nobody reads what the step leaves behind. Otherwise the AI writes it, and the code can only do the first readings.</param>
    /// <param name="wrong">The cases that went badly: a way that would have gone on with one of them does not see the difference.</param>
    public static AgentLearnedWay? Learn(IReadOnlyList<AgentWorkCase> cases, IReadOnlyList<AgentWorkCase> wrong, Func<string, bool> isRead, bool mayEnd)
    {
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(wrong);
        ArgumentNullException.ThrowIfNull(isRead);

        if (cases.Count < MinCases || cases.Select(work => work.Subject.Id).Distinct().Count() < MinCases || cases.Select(work => work.StartedAt.Date).Distinct().Count() < MinDays)
            return null;

        var whole = mayEnd ? Tried(cases, isRead, ends: true) : null;
        return whole is not null && whole.Recognized.Count(same => same) >= LeastRecognized * cases.Count && !wrong.Any(work => WouldAct(whole.Way, work))
            ? whole
            : Tried(cases, isRead, ends: false);
    }

    private static AgentLearnedWay? Tried(IReadOnlyList<AgentWorkCase> cases, Func<string, bool> isRead, bool ends)
    {
        if (Write(cases, isRead, ends) is not { } way)
            return null;

        var recognized = new List<bool>(cases.Count);
        for (var i = 0; i < cases.Count; i++)
        {
            if (Write([.. cases.Where((_, other) => other != i)], isRead, ends) is not { } others)
            {
                recognized.Add(false);
                continue;
            }

            if (Replay(others, cases[i]) is not { } same)
                return null;
            recognized.Add(same);
        }

        return new AgentLearnedWay(way, recognized);
    }

    /// <returns>Whether the way does the case to its end; <c>null</c> when it would have done something else.</returns>
    private static bool? Replay(AgentStepWay way, AgentWorkCase work)
    {
        for (var done = 0; done <= way.Moves.Count; done++)
        {
            if (done == way.Moves.Count && !way.Ends)
                return true;
            if (done > work.Turns.Count)
                return null;
            if (AgentWayFollower.Next(way, work with { Turns = [.. work.Turns.Take(done)] }) is not { } next)
                return false;
            if (next.Tool is null)
                return work.IsWhole && done == work.Turns.Count ? true : null;
            if (done == work.Turns.Count || next.Tool != work.Turns[done].Tool || !AgentWayFollower.Same(next.Input!.Value, work.Turns[done].Input))
                return null;
        }

        return true;
    }

    private static bool WouldAct(AgentStepWay way, AgentWorkCase work)
    {
        for (var done = 0; done <= work.Turns.Count; done++)
        {
            if (AgentWayFollower.Next(way, work with { Turns = [.. work.Turns.Take(done)] }) is not { } next)
                return false;
            if (next.Tool is null || !way.Moves[done].Reads)
                return true;
        }

        return false;
    }

    private static AgentStepWay? Write(IReadOnlyList<AgentWorkCase> cases, Func<string, bool> isRead, bool ends)
    {
        var length = cases.Min(work => work.Turns.Count);
        if (length == 0 || (ends && (length > AgentStepWay.MostMoves || cases.Any(work => !work.IsWhole || work.Turns.Count != length || SpeaksOfTime().IsMatch(work.Instructions)))))
            return null;

        var hasConstants = false;
        var moves = new List<AgentWayMove>();
        for (var i = 0; i < Math.Min(length, AgentStepWay.MostMoves); i++)
        {
            var tool = cases[0].Turns[i].Tool;
            var reads = isRead(tool);
            if ((!ends && !reads) || cases.Any(work => work.Turns[i].Tool != tool || !AgentWayFollower.WentWell(work.Turns[i])))
                break;

            var writer = new InputWriter([.. cases.Select(work => AgentWayPlaces.ReadBefore(work, i))]);
            if (writer.Write([.. cases.Select(work => work.Turns[i].Input)]) is not { } input)
                break;

            hasConstants |= writer.HasConstants;
            moves.Add(new AgentWayMove(tool, input, reads, ends ? [.. cases.Select(work => AgentWayFollower.FactsOf(work, i).Mark).Distinct(StringComparer.Ordinal)] : []));
        }

        if (moves.Count == 0 || (ends && moves.Count != length))
            return null;
        if (!ends)
            return new AgentStepWay { Moves = moves };

        return new AgentStepWay
        {
            Moves = moves,
            Ends = true,
            Cases = [.. cases.Select(work => AgentWayFollower.FactsOf(work).Mark).Distinct(StringComparer.Ordinal)],
            LeastMinutes = cases.Min(work => work.MinutesLeft) * 9 / 10,
            Houses = hasConstants ? [.. cases.Select(work => work.Subject.PropertyId).OfType<Guid>().Distinct()] : null,
            Memories = [.. cases.Select(work => work.Memories).Distinct(StringComparer.Ordinal)],
            Ranges = cases.SelectMany(work => Enumerable.Range(0, length).Select(turn => AgentWayFollower.FactsOf(work, turn)).Append(AgentWayFollower.FactsOf(work)))
                .SelectMany(facts => facts.Ranges)
                .GroupBy(range => range.Key, StringComparer.Ordinal)
                .ToDictionary(same => same.Key, same => new AgentWayRange(same.Min(range => range.Value.From), same.Max(range => range.Value.To)), StringComparer.Ordinal),
        };
    }

    private sealed class InputWriter(IReadOnlyList<JsonElement> read)
    {
        private readonly IReadOnlyList<ILookup<string, string>> _places =
            [.. read.Select(one => AgentWayPlaces.All(one).ToLookup(found => found.Value.GetRawText(), found => found.Place, StringComparer.Ordinal))];

        private readonly HashSet<string> _amongMany = [.. read.SelectMany(one => AgentWayPlaces.AmongMany(one))];

        /// <summary>Something in it is the same in every case, and nothing the agent read says why.</summary>
        public bool HasConstants { get; private set; }

        public JsonElement? Write(IReadOnlyList<JsonElement> values)
        {
            var first = values[0];
            if (values.Any(value => value.ValueKind != first.ValueKind))
                return null;

            switch (first.ValueKind)
            {
                case JsonValueKind.Object:
                    var names = first.EnumerateObject().Select(member => member.Name).ToList();
                    if (names.Any(name => name.StartsWith('$')) || values.Any(value => !value.EnumerateObject().Select(member => member.Name).ToHashSet(StringComparer.Ordinal).SetEquals(names)))
                        return null;

                    var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    foreach (var name in names)
                    {
                        if (Write([.. values.Select(value => value.GetProperty(name))]) is not { } member)
                            return null;
                        members[name] = member;
                    }

                    return AgentJson.ToElement(members);
                case JsonValueKind.Array:
                    if (values.Any(value => value.GetArrayLength() != first.GetArrayLength()))
                        return null;

                    var items = Enumerable.Range(0, first.GetArrayLength()).Select(i => Write([.. values.Select(value => value[i])])).ToList();
                    return items.Contains(null) ? null : AgentJson.ToElement(items);
                default:
                    return Leaf(values);
            }
        }

        private JsonElement? Leaf(IReadOnlyList<JsonElement> values)
        {
            var isSame = values.All(value => JsonElement.DeepEquals(value, values[0]));
            if (values[0].ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                return isSame ? values[0] : null;

            var places = values.Select((value, i) => _places[i][value.GetRawText()]).Aggregate((all, some) => all.Intersect(some, StringComparer.Ordinal)).Take(MostPlaces).ToList();
            if (places.Count > 0)
                return AgentJson.ToElement(new Dictionary<string, object?>(StringComparer.Ordinal) { [AgentWayPlaces.From] = places, [AgentWayPlaces.Is] = isSame ? values[0] : null }
                    .Where(member => member.Value is not null).ToDictionary(member => member.Key, member => member.Value));

            if (!isSame || (values[0].ValueKind == JsonValueKind.String && _amongMany.Contains(values[0].GetString()!)))
                return null;

            HasConstants = true;
            return values[0];
        }
    }

    // A rule on the day or the hour may not have come up yet in the cases, and nothing in them would tell.
    [GeneratedRegex(
        @"\b(?:luned|marted|mercoled|gioved|venerd|sabat|domenic|weekend|week-end|fine settimana|feriali|festiv|mattin|pomerigg|ser[ae]\b|nott[ei]\b|gennaio|febbraio|marzo\b|aprile|maggio|giugno|luglio|agosto|settembre|ottobre|novembre|dicembre|estat|invern|stagion|dopo le \d|entro le \d|prima delle \d|monday|tuesday|wednesday|thursday|friday|saturday|sunday|weekday|holiday|morning|afternoon|evening|night|january|february|april|june|july|august|september|october|november|december|summer|winter|season|(?:after|before|by) \d)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpeaksOfTime();
}
