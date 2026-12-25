using System.ComponentModel.DataAnnotations;
using Casazen.Core.Agents.Contracts;

namespace Casazen.Core.Agents.Options;

// The limits are the ceiling of every script: a request can ask for less, never for more.
public sealed class AgentScriptOptions
{
    public const string SectionName = "AgentScripts";

    /// <summary>Time the script may compute. The time CasaZen takes to answer its calls is counted apart, in <see cref="MaxToolWaitMs"/>.</summary>
    [Range(100, 60_000)]
    public int TimeoutMs { get; set; } = 5_000;

    [Range(8, 256)]
    public int MemoryMb { get; set; } = 32;

    [Range(1_000, 10_000_000)]
    public int MaxStatements { get; set; } = 200_000;

    [Range(1, 1_000)]
    public int MaxCalls { get; set; } = 50;

    [Range(1_024, 4_194_304)]
    public int MaxOutputBytes { get; set; } = 262_144;

    [Range(1_024, 262_144)]
    public int MaxCodeBytes { get; set; } = 65_536;

    [Range(1_024, 4_194_304)]
    public int MaxInputBytes { get; set; } = 1_048_576;

    [Range(1_024, 1_048_576)]
    public int MaxCallInputBytes { get; set; } = 65_536;

    [Range(1_024, 4_194_304)]
    public int MaxToolResultBytes { get; set; } = 1_048_576;

    /// <summary>
    /// What a script read is kept with its run until the step ends, so that after a yes it reads the same. A script that read more than this can still give back a result, but it does
    /// nothing: starting again it could not be recognized.
    /// </summary>
    [Range(1_024, 16_777_216)]
    public int MaxKeptReadBytes { get; set; } = 2_097_152;

    [Range(1_000, 600_000)]
    public int MaxToolWaitMs { get; set; } = 60_000;

    [Range(1_000, 60_000)]
    public int StartupTimeoutMs { get; set; } = 15_000;

    [Range(1, 16)]
    public int MaxConcurrentProcesses { get; set; } = 2;

    [Range(0, 300_000)]
    public int QueueTimeoutMs { get; set; } = 30_000;

    /// <summary>IANA zone of the dates a script reads or writes without an offset.</summary>
    [Required]
    public string TimeZone { get; set; } = "Europe/Rome";

    public AgentScriptLimits ToLimits() => new(TimeoutMs, MemoryMb, MaxStatements, MaxCalls, MaxOutputBytes);

    public AgentScriptLimits Restrict(AgentScriptLimits requested)
    {
        ArgumentNullException.ThrowIfNull(requested);
        return new AgentScriptLimits(
            Math.Clamp(requested.TimeoutMs, 1, TimeoutMs),
            Math.Clamp(requested.MemoryMb, 1, MemoryMb),
            Math.Clamp(requested.MaxStatements, 1, MaxStatements),
            Math.Clamp(requested.MaxCalls, 0, MaxCalls),
            Math.Clamp(requested.MaxOutputBytes, 1, MaxOutputBytes));
    }
}
