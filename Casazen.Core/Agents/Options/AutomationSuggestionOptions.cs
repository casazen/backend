namespace Casazen.Core.Agents.Options;

/// <summary>When a repeated action is worth proposing. The staff changes these values in the configuration.</summary>
public sealed class AutomationSuggestionOptions
{
    public const string SectionName = "Agents:Suggestions";

    public int Count { get; set; } = 5;

    public int WindowDays { get; set; } = 30;

    public int Days { get; set; } = 3;

    /// <summary>The share of the cases with the same choice in the same situation.</summary>
    public decimal Consistency { get; set; } = 0.8m;

    /// <summary>From here on the habit is so clear that the proposal can open by itself, right after the action.</summary>
    public decimal PopupConsistency { get; set; } = 0.95m;

    public int WeeksInARow { get; set; } = 4;

    public int SnoozeDays { get; set; } = 30;

    public int NoticesPerDay { get; set; } = 1;

    /// <summary>How long after the action the recognition runs: the transaction of the action has to be over.</summary>
    public int DelaySeconds { get; set; } = 5;
}
