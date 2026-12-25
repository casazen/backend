using System.Security.Claims;

namespace Casazen.Web.Agents.Mcp;

/// <summary>What the person let the assistant do. It only narrows: the permissions of the person in CasaZen are checked anyway.</summary>
public static class AgentMcpScopes
{
    public const string ClaimType = "scope";
    public const string Read = "agents:read";

    /// <summary>To ask for writes. Who may ask for them may also read.</summary>
    public const string Write = "agents:write";

    public static bool MayRead(ClaimsPrincipal? user) => Has(user, Read) || MayWrite(user);

    public static bool MayWrite(ClaimsPrincipal? user) => Has(user, Write);

    private static bool Has(ClaimsPrincipal? user, string scope) =>
        user is not null && user.FindAll(ClaimType).SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Contains(scope, StringComparer.Ordinal);
}
