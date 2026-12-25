using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Improvement;

/// <param name="Result">The outcome, the reason and the output, as the agent read them.</param>
/// <param name="ByCode">The AI was not asked for it.</param>
public sealed record AgentWorkTurn(string Tool, JsonElement Input, JsonElement Result, bool ByCode);

/// <summary>A step of a case, while it is under way or after it is over: the same facts the AI reads, and nothing more.</summary>
/// <param name="Instructions">Everything in words that the agent of the step follows.</param>
/// <param name="Before">What the steps before it left for it.</param>
/// <param name="Memories">The fingerprint of what the agent remembers for the case.</param>
public sealed record AgentWorkCase(
    AgentSubject Subject, DateTime StartedAt, DateTime Deadline, string Instructions, string Memories, IReadOnlyDictionary<string, JsonElement> Before, IReadOnlyList<AgentWorkTurn> Turns)
{
    /// <summary>It got to its end, and nobody had to answer a question or to put it right.</summary>
    public bool IsWhole { get; init; }

    public JsonElement Given => AgentJson.ToElement(new
    {
        @case = new { type = Subject.Type, id = Subject.Id, propertyId = Subject.PropertyId, bookingId = Subject.BookingId },
        steps = Before,
    });

    public int MinutesLeft => (int)Math.Clamp((Deadline - StartedAt).TotalMinutes, 0, int.MaxValue);
}
