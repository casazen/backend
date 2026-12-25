using System.Security.Cryptography;
using System.Text;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>Ids for what is shown as a row and is none: the same thing has the same id at every read.</summary>
internal static class AgentIds
{
    public static Guid Of(Guid parent, string name) => new(SHA256.HashData(Encoding.UTF8.GetBytes($"{parent:N}:{name}")).AsSpan(0, 16));
}
