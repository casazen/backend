namespace Casazen.Core.Agents;

/// <summary>Why a flow stopped, or stayed as it was, when a release changed the functions it uses.</summary>
public static class AgentFlowUpdateReasons
{
    /// <summary>In the place of the reason of a version: the app writes the sentence, in the language of who reads.</summary>
    public const string Version = "version.updated";

    public const string Updated = "update.done";

    public const string NeedsConsent = "update.needs_consent";

    public const string NotCertain = "update.not_certain";

    public const string OutOfCredit = "update.out_of_credit";

    /// <summary>The codes that stop a flow until an update goes through: a flow stopped by a person has none of them.</summary>
    public static IReadOnlySet<string> Stops { get; } = new HashSet<string>(StringComparer.Ordinal) { NeedsConsent, NotCertain, OutOfCredit };
}
