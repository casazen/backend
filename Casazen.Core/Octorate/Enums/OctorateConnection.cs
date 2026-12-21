namespace Casazen.Core.Entities.Enums;

public enum OctorateConnectionStatus
{
    Connected = 1,

    /// <summary>
    /// Never connected, disconnected by the host, or the refresh token was refused (ADR-023-R12): no call is made for the org until
    /// the host connects again, and nothing retries by itself (the "Reconnect" To do is raised from this status).
    /// </summary>
    Disconnected = 2,

    Error = 3,
}

/// <summary>
/// The Octorate environment a connection belongs to (ADR-023, NF-28). Sandbox and production share one host: the application
/// credentials decide, and <c>GET /rest/v1/api/configuration</c> reports which one they are (<c>environment</c> = <c>SANDBOX</c> or
/// <c>PRODUCTION</c>). CasaZen's production works with Octorate's production only; every other CasaZen environment (test, local) with
/// the sandbox. Stored as its number; 0 is no environment.
/// </summary>
public enum OctorateEnvironment
{
    Test = 1,

    Production = 2,
}

public enum OctorateMappingStatus
{
    Proposed = 1,

    Confirmed = 2,

    Ambiguous = 3,

    Rejected = 4,
}
