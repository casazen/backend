namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What the Builder had at hand for one request, in keys and codes. Only who tries the Builder opens it: in the application nobody listens.</summary>
internal sealed class BuilderTrace : IDisposable
{
    private static readonly AsyncLocal<BuilderTrace?> Ambient = new();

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

    public static BuilderTrace Open() => Ambient.Value = new BuilderTrace();

    public void Used(string? ready, string? use) => (Ready, ReadyUse) = (ready, use);

    public void Dispose() => Ambient.Value = _before;
}
