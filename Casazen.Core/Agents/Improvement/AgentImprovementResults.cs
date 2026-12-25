using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;

namespace Casazen.Core.Agents.Improvement;

/// <summary>What a proposal rests on, kept with it: the person reads the same numbers it was decided with.</summary>
public sealed record AgentImprovementResults
{
    public AgentErrorKind Kind { get; init; }

    public string Code { get; init; } = string.Empty;

    public string? Tool { get; init; }

    public int Hits { get; init; }

    public int Total { get; init; }

    public int? Weekday { get; init; }

    public Guid? SupplierId { get; init; }

    /// <summary>A person said in words what was wrong.</summary>
    public bool IsCorrection { get; init; }

    /// <summary>What the next version does differently, in one sentence.</summary>
    public AgentFlowText? What { get; init; }

    public string? Verdict { get; init; }

    public IReadOnlyList<AgentImprovementCase> Cases { get; init; } = [];

    /// <summary>How the version ended its observation: confirmed, or why it went back.</summary>
    public string? Ending { get; init; }

    /// <summary>What it costs, when the next version does the same work with less AI. Nothing else is different then.</summary>
    public AgentTokenSaving? Saving { get; init; }

    /// <summary>
    /// The cases of the numbers a person reads. The hostile ones never count, and the one they corrected only when there is nothing else: it helped to write the version.
    /// </summary>
    public IReadOnlyList<AgentImprovementCase> Counted()
    {
        List<AgentImprovementCase> judged = [.. Cases.Where(one => one.Group is AgentCaseGroup.Interested or AgentCaseGroup.Other)];
        return judged.Count > 0 ? judged : [.. Cases.Where(one => one.Group == AgentCaseGroup.Corrected)];
    }

    public string ToJson() => AgentJson.Serialize(this);

    public static AgentImprovementResults FromStored(string json) => AgentJson.Read<AgentImprovementResults>(json) ?? new();
}

/// <param name="Steps">The steps where the code does something by itself.</param>
/// <param name="Ends">All of at least one step, or only the first readings.</param>
/// <param name="Before">The tokens of a case, on average, as they were counted.</param>
/// <param name="After">The same for the next version, worked out on the cases it was not written from.</param>
/// <param name="Recognized">Out of <paramref name="Cases"/>, the ones the code would have done.</param>
public sealed record AgentTokenSaving(IReadOnlyList<string> Steps, bool Ends, int Before, int After, int Recognized, int Cases)
{
    /// <summary>The tokens of a real case with the version in use, once the observation is over.</summary>
    public int? Measured { get; init; }
}

public sealed record AgentImprovementCase(AgentCaseGroup Group, string SubjectType, Guid SubjectId, Guid? PropertyId, Guid? BookingId, bool Before, bool After, string BeforeCode, string AfterCode);

/// <summary>The codes an improvement leaves on a flow and on its versions: the app writes the sentence, in the language of who reads.</summary>
public static class AgentImprovementReasons
{
    public const string Version = "version.improved";

    public const string Worse = "improvement.worse";

    public const string LessAi = "less_ai";
}

public static class AgentImprovementEndings
{
    public const string Confirmed = "confirmed";
    public const string Violation = "violation";
    public const string MoreToPerson = "more_to_person";
    public const string NoSaving = "no_saving";
    public const string ChangedByPerson = "changed_by_person";
}
