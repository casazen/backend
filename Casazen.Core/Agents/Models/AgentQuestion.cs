using System.Text.Json;

namespace Casazen.Core.Agents.Models;

/// <summary>
/// What the person is asked. The words come from <see cref="Code"/> and <see cref="Facts"/> in the language of who reads; <see cref="Title"/> is there only when the author of
/// the flow wrote the question.
/// </summary>
public sealed record AgentQuestion(string Code, IReadOnlyDictionary<string, string> Facts, IReadOnlyList<AgentQuestionOption> Options)
{
    public string? Title { get; init; }

    public string? Detail { get; init; }

    public AgentQuestionInput? Input { get; init; }

    public decimal? Amount { get; init; }

    public string? Currency { get; init; }
}

public sealed record AgentQuestionOption(string Key, bool Primary = false);

public sealed record AgentQuestionInput(string Kind, JsonElement? Value = null)
{
    public const string AmountKind = "amount";

    public const string TextKind = "text";
}
