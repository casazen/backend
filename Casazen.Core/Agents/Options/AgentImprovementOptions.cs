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

    /// <summary>
    /// What an organization may spend in a day on the better versions of its flows and on their updates: the credit is for the work of the flows. 0 turns the limit off.
    /// </summary>
    public int MaxTokensPerDay { get; set; } = 20_000;

    /// <summary>The cases of each kind the two versions are tried on.</summary>
    public int TrialCases { get; set; } = 10;
}
