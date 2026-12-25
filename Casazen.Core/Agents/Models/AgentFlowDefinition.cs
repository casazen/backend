using System.Text.Json;
using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Models;

public sealed record AgentFlowDefinition
{
    public const int CurrentSchema = 2;

    public int Schema { get; init; } = CurrentSchema;

    public AgentFlowGoal? Goal { get; init; }

    public IReadOnlyList<AgentFlowTrigger> Triggers { get; init; } = [];

    public IReadOnlyList<AgentFlowStep> Steps { get; init; } = [];

    public AgentFlowLoop? Loop { get; init; }

    public AgentFlowLimits? Limits { get; init; }

    public IReadOnlyList<string> Ask { get; init; } = [];

    public bool UsesAi() => Steps.Any(step => step.Kind == AgentStepKind.Agent);

    public AgentFlowStep? Find(string key) => Steps.FirstOrDefault(step => string.Equals(step.Key, key, StringComparison.Ordinal));

    /// <summary>The definition the user sees and changes only through the routine: the engine of the routines runs it, not this one.</summary>
    public bool IsOnlyRoutine() => Steps is [{ Kind: AgentStepKind.Routine }];

    /// <summary>
    /// The ways are written by the code from real cases, never by who edits the flow: a step keeps the one it had while its work is the same, and whatever else comes in is dropped.
    /// </summary>
    public AgentFlowDefinition WithWaysOf(AgentFlowDefinition? before) => this with
    {
        Steps = [.. Steps.Select(step => step with { Way = before?.Find(step.Key) is { } old && old.Message == step.Message && old.Skills.SequenceEqual(step.Skills) && old.Tools.SequenceEqual(step.Tools) ? old.Way : null })],
    };

    public string ToJson() => AgentJson.Serialize(this);

    /// <exception cref="JsonException">The text is not a definition: malformed, of the wrong type, or with a member nobody knows.</exception>
    public static AgentFlowDefinition Parse(JsonElement json) =>
        json.ValueKind == JsonValueKind.Object
            ? json.Deserialize<AgentFlowDefinition>(AgentJson.Strict)!
            : throw new JsonException("A flow definition is an object.");

    // Read with the tolerant options: a version saved by an older release stays readable.
    public static AgentFlowDefinition? FromStored(string json) => AgentJson.Read<AgentFlowDefinition>(json);
}

public sealed record AgentFlowGoal
{
    public string Text { get; init; } = string.Empty;

    public IReadOnlyList<string> Checks { get; init; } = [];

    public AgentFlowDeadline? Deadline { get; init; }
}

public sealed record AgentFlowDeadline(string Before, int Minutes);

public static class AgentDeadlineAnchors
{
    public const string NextArrival = "nextArrival";

    public const string CheckIn = "checkIn";

    public const string CheckOut = "checkOut";

    public static IReadOnlyList<string> All { get; } = [NextArrival, CheckIn, CheckOut];
}

/// <summary>
/// When a flow starts by itself. <see cref="Event"/> is a start of the routines (<c>checkoutOccurred</c>, or <c>beforeCheckin</c> with <see cref="OffsetHours"/>); a schedule has
/// <see cref="Time"/> on the clock of Rome and <see cref="Days"/> from 1 (Monday) to 7, none for every day. A webhook has the <see cref="Fields"/> the flow reads of the call: the
/// steps find them under <c>@webhook</c>. A request always starts a flow, declared or not.
/// </summary>
public sealed record AgentFlowTrigger
{
    public AgentTriggerKind Kind { get; init; }

    public string? Event { get; init; }

    public int? OffsetHours { get; init; }

    public IReadOnlyList<int> Days { get; init; } = [];

    public string? Time { get; init; }

    public IReadOnlyList<string> Fields { get; init; } = [];
}

public sealed record AgentFlowStep
{
    public string Key { get; init; } = string.Empty;

    public AgentStepKind Kind { get; init; }

    public IReadOnlyList<string> After { get; init; } = [];

    public string? When { get; init; }

    public IReadOnlyList<string> Skills { get; init; } = [];

    public IReadOnlyList<string> Tools { get; init; } = [];

    public string? Routine { get; init; }

    public string? Script { get; init; }

    public string? Target { get; init; }

    public string? Message { get; init; }

    public IReadOnlyList<string> Input { get; init; } = [];

    public AgentFlowReject? OnReject { get; init; }

    public AgentFlowText? Name { get; init; }

    public string? AgentName { get; init; }

    public AgentStepWay? Way { get; init; }
}

public sealed record AgentFlowReject(string To, int Max);

public sealed record AgentFlowText(string It, string En);

public sealed record AgentFlowLoop
{
    public string? Kind { get; init; }

    public int? MaxAiDecisions { get; init; }

    public int? MaxRevisions { get; init; }

    public string? OnTransientError { get; init; }

    public string? OnFailure { get; init; }
}

public static class AgentLoopRules
{
    public const string RetryOnce = "retryOnce";

    public const string HandOver = "handOver";

    public const string NextSupplier = "nextSupplier";

    public const string Stop = "stop";

    public const string Continue = "continue";

    public static IReadOnlyList<string> Kinds { get; } = ["delegated", "event", "react", "interactive", "scheduled"];

    public static IReadOnlyList<string> OnTransientError { get; } = [RetryOnce, HandOver];

    public static IReadOnlyList<string> OnFailure { get; } = [HandOver, NextSupplier, Stop, Continue];
}

public sealed record AgentFlowLimits
{
    public const int DefaultMaxSteps = 12;
    public const int DefaultMaxTokens = 60_000;
    public const string DefaultCurrency = "EUR";

    public int MaxSteps { get; init; } = DefaultMaxSteps;

    public int MaxTokens { get; init; } = DefaultMaxTokens;

    public decimal? MaxAmount { get; init; }

    public string Currency { get; init; } = DefaultCurrency;
}
