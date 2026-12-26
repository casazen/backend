using Casazen.Core.Agents.Entities;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>What the training counts a case under.</summary>
internal sealed record EvaluationStudy(string Family, string? Kind)
{
    public IReadOnlyList<string> Skills { get; init; } = [];

    public bool IsUnseen { get; init; }

    public int Repetition { get; init; } = 1;

    /// <summary>The card, the recipe or the ready flow that already solves it, when somebody wrote one.</summary>
    public IReadOnlyList<string> SolvedBy { get; init; } = [];

    /// <summary>The kind of end that was expected, whatever name it has.</summary>
    public bool HasNoSolution { get; init; }

    /// <summary>Of the exam: nobody reads how it went, only how many went well.</summary>
    public bool IsSecret { get; init; }

    public string Area => Family.Split('.')[0];

    public void WriteOn(AgentEvaluationResult result)
    {
        (result.Area, result.Family, result.Kind, result.IsUnseen, result.Repetition) = (Area, Family, Kind, IsUnseen, Repetition);
        result.Skills = [.. Skills];
    }
}
