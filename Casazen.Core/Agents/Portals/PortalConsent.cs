using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Portals;

/// <summary>
/// The text a person agrees to before CasaZen signs in with something only they hold. A change of the words is a new version, and a new version asks everybody again.
/// </summary>
public static class PortalConsent
{
    public const string SpidVersion = "spid-2026-12-24";

    public const string CodesVersion = "codes-2026-12-24";

    /// <summary>
    /// Every version ever shown, with the name of its text. A new one is added and none is removed: the register of the consents names them, and who gave one can ask what it said.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Texts { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [SpidVersion] = "AgentPortalConsentSpid20261224",
        [CodesVersion] = "AgentPortalConsentCodes20261224",
    };

    public static string? VersionFor(PortalAccessKind kind) => kind switch
    {
        PortalAccessKind.SpidAutomatic => SpidVersion,
        PortalAccessKind.OtpApp or PortalAccessKind.OtpEmail or PortalAccessKind.OtpSms => CodesVersion,
        _ => null,
    };

    public static bool IsPersonal(PortalAccessKind kind) => kind == PortalAccessKind.SpidAutomatic;

    /// <summary>The site was opened by the identity of one person, entrusted or used in front of the page: without them in the organization nobody may use what it left open.</summary>
    public static bool OpensWithAPerson(PortalAccessKind kind) => kind is PortalAccessKind.SpidAutomatic or PortalAccessKind.Assisted;
}
