using System.Text.Json;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Improvement;

/// <summary>The next action of a way, or the end of the step when <paramref name="Tool"/> is <c>null</c>.</summary>
public sealed record AgentWayStep(string? Tool, JsonElement? Input);

/// <summary>Follows a way on a case, one action at a time. It has no opinion: whatever it has not seen before is for the AI.</summary>
public static class AgentWayFollower
{
    private const string Ok = "ok";
    private const string WouldAsk = "needsConfirmation";

    /// <param name="isTrial">Nothing is really done: what a write gives back is not there to be looked at.</param>
    public static AgentWayStep? Next(AgentStepWay way, AgentWorkCase work, bool isTrial = false)
    {
        ArgumentNullException.ThrowIfNull(way);
        ArgumentNullException.ThrowIfNull(work);

        var done = work.Turns.Count;
        if (done > way.Moves.Count || (done == way.Moves.Count && !way.Ends) || (way.Ends && !IsKnown(way, work)))
            return null;

        for (var i = 0; i < done; i++)
        {
            var (move, turn) = (way.Moves[i], work.Turns[i]);
            if (turn.Tool != move.Tool || InputOf(move, work, i) is not { } input || !Same(input, turn.Input) || !WentWell(turn, isTrial))
                return null;
            if (way.Ends && (move.Reads || !isTrial) && !(FactsOf(work, i) is var facts && move.Answers.Contains(facts.Mark, StringComparer.Ordinal) && facts.FitsIn(way.Ranges)))
                return null;
        }

        if (done == way.Moves.Count)
            return new AgentWayStep(null, null);
        return InputOf(way.Moves[done], work, done) is { } next ? new AgentWayStep(way.Moves[done].Tool, next) : null;
    }

    internal static bool Same(JsonElement one, JsonElement other) => AgentJson.Fingerprint(string.Empty, one) == AgentJson.Fingerprint(string.Empty, other);

    internal static bool WentWell(AgentWorkTurn turn, bool isTrial = false) =>
        turn.Result.ValueKind == JsonValueKind.Object && turn.Result.TryGetProperty("outcome", out var outcome) && outcome.ValueKind == JsonValueKind.String
        && (outcome.GetString() == Ok || (isTrial && outcome.GetString() == WouldAsk));

    internal static AgentWayFacts FactsOf(AgentWorkCase work, int turn) =>
        AgentWayFacts.Of(work.Turns[turn].Result, turn.ToString(System.Globalization.CultureInfo.InvariantCulture), work.Instructions, work.StartedAt);

    internal static AgentWayFacts FactsOf(AgentWorkCase work) => AgentWayFacts.Of(work.Given, "given", work.Instructions, work.StartedAt);

    private static JsonElement? InputOf(AgentWayMove move, AgentWorkCase work, int turn) => AgentWayPlaces.Fill(move.Input, AgentWayPlaces.ReadBefore(work, turn));

    private static bool IsKnown(AgentStepWay way, AgentWorkCase work) =>
        way.Memories.Contains(work.Memories, StringComparer.Ordinal)
        && work.MinutesLeft >= way.LeastMinutes
        && (way.Houses is not { } houses || (work.Subject.PropertyId is { } house && houses.Contains(house)))
        && FactsOf(work) is var facts && way.Cases.Contains(facts.Mark, StringComparer.Ordinal) && facts.FitsIn(way.Ranges);
}
