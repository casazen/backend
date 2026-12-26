using System.Text;

namespace Casazen.Infrastructure.Agents.Services.Knowledge;

/// <summary>How one kind of request is solved. It is written by the developers and is the same for every organization.</summary>
public sealed record KnowledgeCard
{
    /// <summary>What one of them may cost at every request, as it is written for the model.</summary>
    public const int MostTokens = 120;

    public required string Key { get; init; }

    public required string Area { get; init; }

    /// <summary>How people say it. Only the search reads it: the model never does.</summary>
    public required IReadOnlyList<string> Says { get; init; }

    public required string When { get; init; }

    public required string Do { get; init; }

    public IReadOnlyList<string> Uses { get; init; } = [];

    public string? Never { get; init; }

    public string? Ask { get; init; }

    public required string Outcome { get; init; }

    /// <summary>The recipe that does all of it: when nothing is different the code writes the plan.</summary>
    public string? Recipe { get; init; }

    /// <param name="withQuestion">Who writes the flow has already gone past the questions.</param>
    /// <param name="recipe">The key to say, when this person can have it.</param>
    internal string ForTheModel(bool withQuestion, string? recipe = null)
    {
        var text = new StringBuilder("- ").Append(Ended(When)).Append(' ').Append(Ended(Do));
        if (Never is not null)
            text.Append(" Never: ").Append(Ended(Never));
        if (withQuestion && Ask is not null)
            text.Append(" Ask: ").Append(Ended(Ask));
        if (recipe is not null)
            text.Append(" ready: ").Append(recipe);
        return text.ToString();
    }

    private static string Ended(string text) => text.TrimEnd() is var clean && clean[^1] is '.' or '?' or '!' ? text.TrimEnd() : $"{text.TrimEnd()}.";
}
