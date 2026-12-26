using System.Globalization;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What a function still needs, as a question of the app: nothing of it is written by the AI.</summary>
internal static class BuilderForm
{
    private const string ChoiceKey = "choice_";

    /// <param name="problem">Why what was given cannot be used.</param>
    public static AgentRequestQuestion QuestionFor(AgentToolNeed need, BuilderPlaces places, string? problem) =>
        new(problem is null ? need.Question : $"{problem} {need.Question}", KindOf(need), AgentRequestQuestionPurpose.Data) { Options = OptionsOf(need, places), AllowText = true };

    public static AgentToolNeedChoice? ChoiceOf(AgentToolNeed need, string key) => need.Choices.Where((choice, index) => KeyOf(need, choice, index) == key).FirstOrDefault();

    public static string? HouseOf(AgentToolNeedChoice choice, AgentToolNeed need) =>
        need.Kind == AgentToolNeedKind.House && choice.Input.TryGetProperty(need.Argument, out var house) ? house.GetString() : null;

    /// <summary>What the conversation already says: who was named is not asked for.</summary>
    public static JsonElement? KnownFor(AgentToolNeed need, JsonElement given, IReadOnlyList<AgentRequestName> names, IReadOnlyList<AgentRequestName>? houses = null)
    {
        if (need.Again || given.TryGetProperty(need.Argument, out _))
            return null;

        return need.Kind switch
        {
            AgentToolNeedKind.House when Only(AgentRequestNameKind.House) is { Id: { } house } => ValueOf(need.Argument, house),
            // Who has one house speaks of that one.
            AgentToolNeedKind.House when houses is [{ Id: { } house }] && !names.Any(name => name.Kind == AgentRequestNameKind.House) => ValueOf(need.Argument, house),
            AgentToolNeedKind.PersonName when Only(AgentRequestNameKind.Guest) is { Id: { } guest } && need.OtherArguments is [var identifier, ..] => ValueOf(identifier, guest),
            AgentToolNeedKind.PersonName when Only(AgentRequestNameKind.Guest) is { } guest => ValueOf(need.Argument, guest.Label),
            _ => null,
        };

        AgentRequestName? Only(AgentRequestNameKind kind) => names.Where(name => name.Kind == kind).ToList() is [var only] ? only : null;
    }

    /// <summary>The houses the words speak of, by their whole name or by a word only one of them has.</summary>
    public static IEnumerable<AgentRequestName> HousesIn(string words, IReadOnlyList<AgentRequestName> houses)
    {
        const int LongEnough = 4;
        var said = BuilderAnswerWords.Of(words);
        return houses.Where(house => BuilderAnswerWords.Of(house.Label) is var label && label.Count > 0
            && (label.All(said.Contains) || label.Any(word => word.Length >= LongEnough && said.Contains(word) && houses.Count(other => BuilderAnswerWords.Of(other.Label).Contains(word)) == 1)));
    }

    private static AgentRequestQuestionKind KindOf(AgentToolNeed need) => need.Kind switch
    {
        AgentToolNeedKind.House => AgentRequestQuestionKind.Property,
        _ when need.Choices.Count > 0 => AgentRequestQuestionKind.Choice,
        AgentToolNeedKind.Day or AgentToolNeedKind.DayOrNumber => AgentRequestQuestionKind.Date,
        AgentToolNeedKind.Amount => AgentRequestQuestionKind.Amount,
        _ => AgentRequestQuestionKind.Text,
    };

    // The app lists the houses by itself, with their pictures: options are only for when there are few to choose from.
    private static IReadOnlyList<AgentRequestOption> OptionsOf(AgentToolNeed need, BuilderPlaces places) =>
        need is { Kind: AgentToolNeedKind.House, Choices.Count: 0 }
            ? places.Houses.Count > BuilderDirectory.MaxFound ? [] : [.. places.Houses.Select(house => new AgentRequestOption(house.Id!, house.Label))]
            : [.. need.Choices.Select((choice, index) => new AgentRequestOption(KeyOf(need, choice, index), choice.Label, choice.Detail))];

    private static string KeyOf(AgentToolNeed need, AgentToolNeedChoice choice, int index) => HouseOf(choice, need) ?? string.Create(CultureInfo.InvariantCulture, $"{ChoiceKey}{index + 1}");

    private static JsonElement ValueOf(string argument, string value) => AgentToolInput.With(AgentJson.Empty, new Dictionary<string, string>(StringComparer.Ordinal) { [argument] = value });
}
