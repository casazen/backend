using Casazen.Core.Agents.Enums;

namespace Casazen.Core.Agents.Portals;

/// <summary>
/// The text a person agrees to before CasaZen signs in with something only they hold. A change of the words is a new version, and a new version asks everybody again.
/// </summary>
public static class PortalConsent
{
    public const string SpidVersion = "spid-2026-12-24";

    public const string CodesVersion = "codes-2026-12-24";

    public static string? VersionFor(PortalAccessKind kind) => kind switch
    {
        PortalAccessKind.SpidAutomatic => SpidVersion,
        PortalAccessKind.OtpApp or PortalAccessKind.OtpEmail or PortalAccessKind.OtpSms => CodesVersion,
        _ => null,
    };

    public static bool IsPersonal(PortalAccessKind kind) => kind == PortalAccessKind.SpidAutomatic;
}
