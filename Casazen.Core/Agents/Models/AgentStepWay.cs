using System.Text.Json;

namespace Casazen.Core.Agents.Models;

/// <summary>
/// The actions an agent always does in a step, written from its own finished cases. The code does them before asking the AI, and only while the case looks like the ones it was written
/// from: at the first difference the AI goes on from there, as if this were not here.
/// </summary>
public sealed record AgentStepWay
{
    public const int MostMoves = 12;

    /// <summary>The task, the skills and the functions it was learned with. When they change it says nothing any more.</summary>
    public string Fit { get; init; } = string.Empty;

    public IReadOnlyList<AgentWayMove> Moves { get; init; } = [];

    /// <summary>The moves are all of the work, and the step ends after them. Otherwise they are only the first readings.</summary>
    public bool Ends { get; init; }

    /// <summary>What the case, and what came before the step, looked like.</summary>
    public IReadOnlyList<string> Cases { get; init; } = [];

    /// <summary>The least time a case had before its deadline.</summary>
    public int LeastMinutes { get; init; }

    /// <summary>The only houses it is good for, when something in it cannot be read from the case. <c>null</c> for all.</summary>
    public IReadOnlyList<Guid>? Houses { get; init; }

    /// <summary>What the agent remembered when it worked like this.</summary>
    public IReadOnlyList<string> Memories { get; init; } = [];

    public IReadOnlyDictionary<string, AgentWayRange> Ranges { get; init; } = new Dictionary<string, AgentWayRange>();
}

/// <param name="Input">The input, with <c>{"$from": [places], "$is": value}</c> where a value comes from the case or from an earlier answer. Every place has to say the same.</param>
/// <param name="Answers">What its answer looked like.</param>
public sealed record AgentWayMove(string Tool, JsonElement Input, bool Reads, IReadOnlyList<string> Answers);

public sealed record AgentWayRange(double From, double To);
