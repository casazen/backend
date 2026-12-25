using System.Text.Json;
using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Builder;

// The shapes the model answers with. They are only what it says: nothing here is trusted before the code that reads it has looked every name up.
internal sealed record Understanding
{
    public string Intent { get; init; } = string.Empty;

    public string Wish { get; init; } = string.Empty;

    public string Reply { get; init; } = string.Empty;

    public IReadOnlyList<SaidName> Names { get; init; } = [];

    public IReadOnlyList<string> Flows { get; init; } = [];

    public IReadOnlyList<string> Starts { get; init; } = [];

    public IReadOnlyList<string> Functions { get; init; } = [];

    /// <summary>One call of one function is all of the job: after it there is nothing left to think about.</summary>
    public bool Once { get; init; }

    /// <summary>A message, a task or an alert around a stay is all of the job.</summary>
    public bool Routine { get; init; }

    /// <summary>The key of the flow of CasaZen that does this job, or almost.</summary>
    public string? Ready { get; init; }

    /// <summary>The ready flow is all and only what the person wants.</summary>
    public bool Exact { get; init; }

    public SaidPage? Page { get; init; }

    public string? Memory { get; init; }

    public SaidQuestion? Question { get; init; }

    public SaidLack? Lacking { get; init; }

    public const string Automation = "automation";
    public const string Change = "change";
    public const string Action = "action";
    public const string OpenPage = "page";
    public const string Remember = "remember";
    public const string Unsupported = "unsupported";
    public const string Unclear = "unclear";
}

internal sealed record SaidName(string Kind, string Text);

internal sealed record SaidPage(string Key, IReadOnlyList<SaidValue>? Filters);

internal sealed record SaidValue(string Name, string Value);

internal sealed record SaidQuestion(string Text, string? Kind, IReadOnlyList<SaidOption>? Options);

internal sealed record SaidOption(string Label, string? Detail);

internal sealed record SaidLack(string? Title, string? Why, string? Nearest, string? Function);

internal sealed record PlanAnswer
{
    public string? Relation { get; init; }

    public string? Flow { get; init; }

    public string? Before { get; init; }

    public string? After { get; init; }

    public SaidQuestion? Question { get; init; }

    public SaidLack? Cannot { get; init; }

    public string? Name { get; init; }

    public string? Goal { get; init; }

    public string? Words { get; init; }

    public IReadOnlyList<string>? Houses { get; init; }

    public decimal? MaxAmount { get; init; }

    public IReadOnlyList<AgentFlowTrigger>? Starts { get; init; }

    public IReadOnlyList<string>? Checks { get; init; }

    public IReadOnlyList<string>? Ask { get; init; }

    public AgentFlowDeadline? Deadline { get; init; }

    public IReadOnlyList<PlanStep>? Steps { get; init; }

    /// <summary>The key of the flow of CasaZen this one starts from.</summary>
    public string? Ready { get; init; }

    public const string NoRelation = "none";
    public const string Covers = "covers";
    public const string Changes = "change";
    public const string Conflicts = "conflict";
}

internal sealed record PlanStep
{
    public string Key { get; init; } = string.Empty;

    public bool? Keep { get; init; }

    public string? Kind { get; init; }

    public string? Title { get; init; }

    public string? AgentName { get; init; }

    public string? Why { get; init; }

    public IReadOnlyList<string>? After { get; init; }

    public string? When { get; init; }

    public IReadOnlyList<string>? Tools { get; init; }

    public IReadOnlyList<string>? Skills { get; init; }

    public IReadOnlyList<string>? Checks { get; init; }

    public IReadOnlyList<string>? Input { get; init; }

    public string? Message { get; init; }

    public string? Target { get; init; }

    public bool? Spends { get; init; }

    public string? Code { get; init; }

    public string? Explanation { get; init; }

    public string? ExistingRoutine { get; init; }

    public JsonElement? Routine { get; init; }

    public AgentFlowReject? OnReject { get; init; }
}

internal sealed record ActionAnswer(string Status, string? Text, SaidQuestion? Question, SaidPage? Page, SaidLack? Lacking, IReadOnlyList<string>? Functions = null)
{
    /// <summary>It wants functions it was only told the names of.</summary>
    public const string Need = "need";

    public const string Done = "done";
    public const string Ask = "ask";
    public const string OpenPage = "page";
    public const string Cannot = "cannot";

    /// <summary>While the person was giving the values of a function they asked for something else.</summary>
    public const string Other = "other";
}
