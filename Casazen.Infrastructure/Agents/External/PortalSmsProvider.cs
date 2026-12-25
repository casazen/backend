using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents.Options;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>A provider that hands over the text messages that arrive at a number. Another one is another implementation of this.</summary>
public interface IPortalSmsProvider
{
    bool IsConfigured { get; }

    string SignatureHeader { get; }

    /// <summary>The message, or null when the call is not signed by the provider.</summary>
    PortalSms? Read(IReadOnlyDictionary<string, string> form, string? signature);
}

public sealed record PortalSms(string Recipient, string Sender, string Text)
{
    public override string ToString() => nameof(PortalSms);
}

public sealed class TwilioPortalSmsProvider(IOptionsMonitor<PortalOptions> options) : IPortalSmsProvider
{
    public bool IsConfigured => options.CurrentValue.Sms is { AuthToken.Length: > 0, WebhookUrl.Length: > 0, Numbers.Count: > 0 };

    public string SignatureHeader => "X-Twilio-Signature";

    public PortalSms? Read(IReadOnlyDictionary<string, string> form, string? signature)
    {
        ArgumentNullException.ThrowIfNull(form);
        return IsConfigured && IsSigned(form, signature) && form.TryGetValue("To", out var to) && form.TryGetValue("From", out var from) && form.TryGetValue("Body", out var body)
            ? new PortalSms(to, from, body)
            : null;
    }

    private bool IsSigned(IReadOnlyDictionary<string, string> form, string? signature)
    {
        var expected = Sign(options.CurrentValue.Sms.AuthToken!, options.CurrentValue.Sms.WebhookUrl!, form);
        var given = new byte[expected.Length + 1];
        return signature is not null && Convert.TryFromBase64String(signature, given, out var length) && CryptographicOperations.FixedTimeEquals(expected, given.AsSpan(0, length));
    }

    /// <summary>The address called followed by every field, in the order of the names. The function is the one the provider chose.</summary>
    internal static byte[] Sign(string token, string url, IReadOnlyDictionary<string, string> form)
    {
        var text = new StringBuilder(url);
        foreach (var (name, value) in form.OrderBy(field => field.Key, StringComparer.Ordinal))
            text.Append(name).Append(value);
        return HMACSHA1.HashData(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(text.ToString()));
    }
}
