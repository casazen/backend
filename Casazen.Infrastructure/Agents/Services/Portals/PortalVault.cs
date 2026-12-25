using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>
/// Encrypts what a client entrusts for a site with a key of its own, that is not in the database nor in the keys of the application: who gets a copy of both still reads nothing.
/// Each text is tied to its organization, its connection and its use, so it cannot be moved to another row.
/// </summary>
public sealed class PortalVault(IOptionsMonitor<PortalOptions> options, ILogger<PortalVault> logger)
{
    private const string Prefix = "v1.";

    private const int KeyBytes = 32;

    private const string SecretUse = "secret";

    private const string WorkUse = "work";

    public bool IsReady => KeyOf(options.CurrentValue.SecretKey) is not null;

    public PortalSecrets Secrets(PortalConnection connection) => Open<PortalSecrets>(connection.SecretCipher, connection, SecretUse) ?? new PortalSecrets();

    public PortalWork Work(PortalConnection connection) => Open<PortalWork>(connection.SessionCipher, connection, WorkUse) ?? new PortalWork();

    public void Put(PortalConnection connection, PortalSecrets secrets) =>
        connection.SecretCipher = secrets == new PortalSecrets() ? null : Close(secrets, connection, SecretUse);

    public void Put(PortalConnection connection, PortalWork work) =>
        connection.SessionCipher = work == new PortalWork() ? null : Close(work, connection, WorkUse);

    private string Close<T>(T value, PortalConnection connection, string use)
        where T : class
    {
        var key = KeyOf(options.CurrentValue.SecretKey) ?? throw new DomainConflictException(PortalReasons.SecretsUnavailable, "PortalSecretsUnavailable");
        var plain = Encoding.UTF8.GetBytes(AgentJson.Serialize(value));
        var sealedText = new byte[AesGcm.NonceByteSizes.MaxSize + AesGcm.TagByteSizes.MaxSize + plain.Length];
        var nonce = sealedText.AsSpan(0, AesGcm.NonceByteSizes.MaxSize);
        RandomNumberGenerator.Fill(nonce);
        using (var cipher = new AesGcm(key, AesGcm.TagByteSizes.MaxSize))
        {
            cipher.Encrypt(
                nonce, plain, sealedText.AsSpan(nonce.Length + AesGcm.TagByteSizes.MaxSize), sealedText.AsSpan(nonce.Length, AesGcm.TagByteSizes.MaxSize), Bound(connection, use));
        }

        CryptographicOperations.ZeroMemory(plain);
        return Prefix + Convert.ToBase64String(sealedText);
    }

    private T? Open<T>(string? text, PortalConnection connection, string use)
        where T : class
    {
        if (text is null || !text.StartsWith(Prefix, StringComparison.Ordinal))
            return null;

        var sealedText = Convert.FromBase64String(text[Prefix.Length..]);
        var nonce = sealedText.AsSpan(0, AesGcm.NonceByteSizes.MaxSize);
        var tag = sealedText.AsSpan(nonce.Length, AesGcm.TagByteSizes.MaxSize);
        var hidden = sealedText.AsSpan(nonce.Length + tag.Length);
        var plain = new byte[hidden.Length];
        foreach (var key in new[] { options.CurrentValue.SecretKey, options.CurrentValue.PreviousSecretKey }.Select(KeyOf).OfType<byte[]>())
        {
            try
            {
                using var cipher = new AesGcm(key, AesGcm.TagByteSizes.MaxSize);
                cipher.Decrypt(nonce, hidden, tag, plain, Bound(connection, use));
                return AgentJson.Read<T>(Encoding.UTF8.GetString(plain));
            }
            catch (AuthenticationTagMismatchException)
            {
                // Written with the other key.
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        logger.LogError("What was entrusted for portal connection {ConnectionId} of org {OrgId} cannot be read with the configured keys", connection.Id, connection.OrgId);
        return null;
    }

    private static byte[] Bound(PortalConnection connection, string use) => Encoding.UTF8.GetBytes($"{Prefix}{connection.OrgId:N}.{connection.Id:N}.{use}");

    private static byte[]? KeyOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var key = new byte[KeyBytes + 1];
        return Convert.TryFromBase64String(text.Trim(), key, out var length) && length == KeyBytes ? key[..KeyBytes] : null;
    }
}
