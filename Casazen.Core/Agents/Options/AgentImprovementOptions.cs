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
    /// The share of each day an organization may spend on the better versions of its flows and on their updates: the credit is for the work of the flows. 0 turns the limit off.
    /// </summary>
    public int MaxTokensPerDay { get; set; } = 20_000;

    /// <summary>
    /// The days the limit is counted over. Trying two versions on the same cases costs more than the share of one day, and half a comparison decides nothing: it starts only when what the
    /// last days left unused pays for all of it.
    /// </summary>
    public int BudgetDays { get; set; } = 7;

    /// <summary>The cases of each kind the two versions are tried on.</summary>
    public int TrialCases { get; set; } = 10;
}
