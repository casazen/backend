namespace Casazen.Core.Agents;

// The run whose action is being carried out: the events written meanwhile keep its id, so they do not start the flow they come from again.
public static class AgentRunScope
{
    private static readonly AsyncLocal<Guid?> Run = new();

    public static Guid? Current => Run.Value;

    public static IDisposable Enter(Guid? runId)
    {
        var previous = Run.Value;
        Run.Value = runId;
        return new Exit(previous);
    }

    private sealed class Exit(Guid? previous) : IDisposable
    {
        public void Dispose() => Run.Value = previous;
    }
}
