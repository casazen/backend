namespace Casazen.Core.Agents.Options;

public sealed class AgentBuilderOptions
{
    public const string SectionName = "Agents:Builder";

    /// <summary>After these the Builder decides by itself and says what it took for granted.</summary>
    public int MaxQuestions { get; set; } = 4;

    /// <summary>The questions about data a function says are missing, for example those of a new booking, are counted apart.</summary>
    public int MaxDataQuestions { get; set; } = 10;

    public int RequestDays { get; set; } = 7;

    public int MaxTextLength { get; set; } = 2_000;

    /// <summary>How many times one answer may use a tool before it has to end.</summary>
    public int MaxToolCalls { get; set; } = 8;

    public int MaxOutputTokens { get; set; } = 6_000;

    /// <summary>A trial that did not come back after this is taken for lost, and can be started again.</summary>
    public int TrialMinutes { get; set; } = 5;

    public int MaxFileBytes { get; set; } = 10 * 1024 * 1024;
}
