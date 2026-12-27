using Casazen.Core.Agents.Models;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <param name="Stage">understand, act or compose.</param>
/// <param name="Written">What the model answered, as the Builder read it.</param>
/// <param name="Problems">Why it was not taken as it was.</param>
internal sealed record BuilderAttempt(string Stage, string Written, IReadOnlyList<string> Problems);

/// <summary>What the Builder had at hand for one request, in keys and codes. Only who tries the Builder opens it: in the application nobody listens.</summary>
internal sealed class BuilderTrace : IDisposable
{
    private static readonly AsyncLocal<BuilderTrace?> Ambient = new();

    private const int MostAttempts = 16;
    private const int MostCharacters = 2500;

    private readonly BuilderTrace? _before = Ambient.Value;

    private BuilderTrace()
    {
    }

    public static BuilderTrace? Current => Ambient.Value;

    public HashSet<string> Cards { get; } = new(StringComparer.Ordinal);

    /// <summary>The recipe, the ready flow or <c>experience</c> the last flow comes from.</summary>
    public string? Ready { get; private set; }

    /// <summary><c>exact</c> when the code wrote the flow, <c>started</c> when the model began from it.</summary>
    public string? ReadyUse { get; private set; }

    public HashSet<string> Refusals { get; } = new(StringComparer.Ordinal);

    /// <summary>What the model wrote, call after call. Never in a log: it is kept with the case that went wrong, for who studies it.</summary>
    public List<BuilderAttempt> Attempts { get; } = [];

    /// <summary>Where the last question for the person was born.</summary>
    public string? AskedAt { get; private set; }

    public static BuilderTrace Open() => Ambient.Value = new BuilderTrace();

    public void Used(string? ready, string? use) => (Ready, ReadyUse) = (ready, use);

    public void Asked(string stage) => AskedAt = stage;

    public void Wrote(string stage, object written, IEnumerable<string>? problems = null)
    {
        if (Attempts.Count == MostAttempts)
            return;

        var text = AgentJson.Serialize(written);
        Attempts.Add(new BuilderAttempt(stage, text.Length > MostCharacters ? text[..MostCharacters] : text, [.. problems ?? []]));
    }

    public void Dispose() => Ambient.Value = _before;
}
