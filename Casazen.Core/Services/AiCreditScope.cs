namespace Casazen.Core.Services;

/// <summary>
/// The org whose AI add-on pays the AI calls of the current flow (DEC-GEN-90): set by the AI features (the agents and the message
/// assistant), so that the tokens they use come out of that org's monthly credit and the other AI helpers of the platform do not.
/// The value flows with the async context, which keeps going after the feature (the next event on the dispatcher, another helper
/// on the same request), so <see cref="Enter"/> is disposed when that feature ends and restores whoever was paying before.
/// </summary>
public static class AiCreditScope
{
    private static readonly AsyncLocal<Guid?> Org = new();

    public static Guid? Current => Org.Value;

    public static IDisposable Enter(Guid orgId)
    {
        var previous = Org.Value;
        Org.Value = orgId;
        return new Restore(previous);
    }

    public static void Clear() => Org.Value = null;

    private sealed class Restore(Guid? previous) : IDisposable
    {
        public void Dispose() => Org.Value = previous;
    }
}
