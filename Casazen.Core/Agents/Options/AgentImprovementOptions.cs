namespace Casazen.Core.Agents.Options;

public sealed class AgentImprovementOptions
{
    public const string SectionName = "AgentImprovement";

    /// <summary>How far back the finished cases are looked at.</summary>
    public int WindowDays { get; set; } = 60;

    /// <summary>The cases of one flow read each night, the last ones.</summary>
    public int MaxCasesPerFlow { get; set; } = 200;

    /// <summary>The trials use the AI credit of the organization: no more than this many new versions are tried in a night.</summary>
    public int MaxCandidatesPerNight { get; set; } = 2;

    /// <summary>The cases of each kind the two versions are tried on.</summary>
    public int TrialCases { get; set; } = 10;
}
