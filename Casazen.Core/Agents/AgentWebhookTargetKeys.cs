using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents.Entities;

namespace Casazen.Core.Agents;

public static class AgentWebhookTargetKeys
{
    private const int HashLength = 12;

    /// <summary>What the <c>target</c> of a webhook step holds: the host itself, or its beginning and a fingerprint when it is too long.</summary>
    public static string Of(string host)
    {
        ArgumentNullException.ThrowIfNull(host);

        var name = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (name.Length <= AgentWebhookTarget.KeyMaxLength)
            return name;

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..HashLength];
        return $"{name[..(AgentWebhookTarget.KeyMaxLength - HashLength - 1)]}-{hash}";
    }
}
