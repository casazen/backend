using System.Text;
using Casazen.Infrastructure.Http;

namespace Casazen.Infrastructure.External;

/// <summary>The signature of a Resend webhook, which Resend delivers through Svix in <c>svix-id</c>, <c>svix-timestamp</c> and <c>svix-signature</c> (<see cref="WebhookSignature"/>).</summary>
public static class ResendWebhookSignature
{
    public const string SecretPrefix = WebhookSignature.SecretPrefix;

    public const int ToleranceSeconds = WebhookSignature.ToleranceSeconds;

    public static bool HasUsableKey(string? secret) => WebhookSignature.HasUsableKey(secret);

    public static bool IsValid(string? secret, string payload, string? id, string? timestamp, string? signatures, long now)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return WebhookSignature.IsValid(secret, Encoding.UTF8.GetBytes(payload), id, timestamp, signatures, now);
    }
}
