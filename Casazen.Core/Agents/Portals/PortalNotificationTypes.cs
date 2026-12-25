namespace Casazen.Core.Agents.Portals;

/// <summary>The types of the bell about the connected sites. The entity is the connection, and the app writes the sentence in the language of who reads.</summary>
public static class PortalNotificationTypes
{
    /// <summary>CasaZen signed in with the identity of the person: it is said every time.</summary>
    public const string AutomaticAccess = "agent-portal-access";

    /// <summary>The access of the person is needed soon.</summary>
    public const string AccessNeeded = "agent-portal-access-needed";

    /// <summary>The site refused the access: CasaZen stopped and does not try again.</summary>
    public const string Stopped = "agent-portal-stopped";
}
