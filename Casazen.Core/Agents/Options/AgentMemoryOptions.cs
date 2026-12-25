namespace Casazen.Core.Agents.Options;

public sealed class AgentMemoryOptions
{
    public const string SectionName = "Agents:Memory";

    /// <summary>An indication about the guests needs at least this many requests: with fewer it would speak of a few people.</summary>
    public int GuestCases { get; set; } = 10;

    public decimal GuestShare { get; set; } = 0.3m;

    /// <summary>How much more frequent than elsewhere a request has to be for its context («chi arriva dopo le 21») to be worth naming.</summary>
    public decimal ContextLift { get; set; } = 1.25m;

    /// <summary>How far from the other houses a house has to be to have its own indication.</summary>
    public decimal HouseDifference { get; set; } = 0.2m;

    public int HabitWindowDays { get; set; } = 180;

    public decimal HabitShare { get; set; } = 0.8m;
}
