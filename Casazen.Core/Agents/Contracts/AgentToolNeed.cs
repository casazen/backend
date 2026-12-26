using System.Text.Json;

namespace Casazen.Core.Agents.Contracts;

/// <summary>
/// The next value a function needs from the person, said so that CasaZen can ask for it and read the answer without the AI. It stays in the server: the AI only reads what the
/// output says is missing.
/// </summary>
/// <param name="Argument">Where the answer goes.</param>
/// <param name="Question">In the language of the request, with the reason when something given before cannot be used.</param>
public sealed record AgentToolNeed(AgentToolNeedKind Kind, string Argument, string Question)
{
    /// <summary>
    /// Where the other parts of an answer go, in order: the departure after an arrival, the nights in the place of a day, the children and their ages after the adults, the identifier in
    /// the place of a name, the phone number after an e-mail. Without them an answer that says more goes to the AI.
    /// </summary>
    public IReadOnlyList<string> OtherArguments { get; init; } = [];

    /// <summary>The arguments to go on from, when they are not the ones that were given: one of them cannot be used any more, or another one comes with the answer.</summary>
    public JsonElement? Input { get; init; }

    public IReadOnlyList<AgentToolNeedChoice> Choices { get; init; } = [];

    /// <summary>A day written without its year is the first one after this.</summary>
    public DateOnly? After { get; init; }

    /// <summary>The currency of an amount: the same number in another one is another price.</summary>
    public string? Currency { get; init; }

    /// <summary>Something was given and cannot be used: the person is asked, also when the conversation already names a value for it.</summary>
    public bool Again { get; init; }
}

/// <param name="Input">The arguments this choice brings.</param>
public sealed record AgentToolNeedChoice(string Label, JsonElement Input, string? Detail = null)
{
    /// <summary>Other ways to say it, in the languages of the app.</summary>
    public IReadOnlyList<string> Words { get; init; } = [];

    /// <summary>The label in every language of the app: who reads in one and writes in the other says it as it is in theirs.</summary>
    public IReadOnlyList<string> Labels { get; init; } = [];
}

public enum AgentToolNeedKind
{
    House,
    Day,

    /// <summary>A day, or how many from the day before it: the departure or the nights.</summary>
    DayOrNumber,

    People,
    Numbers,
    Number,
    Amount,
    Choice,
    PersonName,
    Email,
    Phone,
    Text,
}
