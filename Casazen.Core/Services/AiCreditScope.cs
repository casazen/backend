namespace Casazen.Core.Services;

/// <summary>
/// The org whose AI add-on pays the AI calls of the current flow (DEC-GEN-90): set by the AI features (the agents and the message
/// assistant), so that the tokens they use come out of that org's monthly credit and the other AI helpers of the platform do not.
/// It flows with the async context and ends with it.
/// </summary>
public static class AiCreditScope
{
    private static readonly AsyncLocal<Guid?> Org = new();

    public static Guid? Current => Org.Value;

    public static void Enter(Guid orgId) => Org.Value = orgId;

    public static void Clear() => Org.Value = null;
}
