namespace Casazen.Core.Agents;

// The run whose action is being carried out: the events written meanwhile keep its id, so they do not start the flow they come from again.
public static class AgentRunScope
{
    private static readonly AsyncLocal<(Guid? Run, bool OnlyCause)> Scope = new();

    public static Guid? Current => Scope.Value.Run;

    // What the handlers of an event do is their own work: the run the event comes from caused it and did not do it.
    public static Guid? Acting => Scope.Value.OnlyCause ? null : Scope.Value.Run;

    public static IDisposable Enter(Guid? runId) => Set((runId, false));

    public static IDisposable EnterAsCause(Guid? runId) => Set((runId, true));

    private static Exit Set((Guid? Run, bool OnlyCause) scope)
    {
        var previous = Scope.Value;
        Scope.Value = scope;
        return new Exit(previous);
    }

    private sealed class Exit((Guid? Run, bool OnlyCause) previous) : IDisposable
    {
        public void Dispose() => Scope.Value = previous;
    }
}
