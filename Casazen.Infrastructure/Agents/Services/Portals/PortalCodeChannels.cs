using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Portals;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>Where the codes of the sites can arrive without the person: an address of CasaZen for each connection, a number for each organization.</summary>
public sealed class PortalCodeChannels(IOptionsMonitor<PortalOptions> options)
{
    private const int SealLength = 16;

    public bool HasMailbox => options.CurrentValue.Mailbox is { Domain.Length: > 0, WebhookSecret.Length: > 0, ApiKey.Length: > 0 } && options.CurrentValue.SecretKey is { Length: > 0 };

    public string? AddressOf(Guid connectionId) => HasMailbox ? $"{connectionId:N}{Seal(connectionId, options.CurrentValue.SecretKey!)}@{options.CurrentValue.Mailbox.Domain}" : null;

    /// <summary>The connection an address belongs to. The seal makes it impossible to write to a connection by guessing its identifier.</summary>
    public Guid? ConnectionOf(string? address)
    {
        const int IdLength = 32;
        var at = address?.IndexOf('@', StringComparison.Ordinal) ?? -1;
        if (!HasMailbox || at != IdLength + SealLength || !address![(at + 1)..].Equals(options.CurrentValue.Mailbox.Domain, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(address[..IdLength], "N", out var id))
        {
            return null;
        }

        // The site keeps writing to the address it was given: a change of key must not lose its codes.
        var written = Encoding.ASCII.GetBytes(address[IdLength..at].ToLowerInvariant());
        return new[] { options.CurrentValue.SecretKey, options.CurrentValue.PreviousSecretKey }
            .Any(key => key is { Length: > 0 } && CryptographicOperations.FixedTimeEquals(written, Encoding.ASCII.GetBytes(Seal(id, key)))) ? id : null;
    }

    public string? PhoneOf(Guid orgId) =>
        options.CurrentValue.Sms is { AuthToken.Length: > 0, WebhookUrl.Length: > 0 } sms ? sms.Numbers.Find(number => number.OrgId == orgId)?.Number : null;

    public Guid? OrgOf(string? number)
    {
        var digits = Digits(number);
        return digits.Length == 0 ? null : options.CurrentValue.Sms.Numbers.Find(known => Digits(known.Number) == digits)?.OrgId;
    }

    /// <summary>Whether the code of this access arrives here by itself.</summary>
    public bool ArrivesAlone(PortalAccessKind kind, Guid orgId) => kind switch
    {
        PortalAccessKind.OtpEmail => HasMailbox,
        PortalAccessKind.OtpSms => PhoneOf(orgId) is not null,
        PortalAccessKind.SpidAutomatic => HasMailbox || PhoneOf(orgId) is not null,
        _ => false,
    };

    /// <summary>True when the sender is one of those the card names: an address, a domain, a number or a short name.</summary>
    public static bool IsFrom(string? sender, IReadOnlyList<string> known)
    {
        if (string.IsNullOrWhiteSpace(sender))
            return false;

        var start = sender.LastIndexOf('<');
        var address = (start >= 0 ? sender[(start + 1)..].TrimEnd('>', ' ') : sender).Trim();
        return known.Any(name =>
            address.Equals(name, StringComparison.OrdinalIgnoreCase)
            || (address.Contains('@', StringComparison.Ordinal) && !name.Contains('@', StringComparison.Ordinal)
                && (address.EndsWith($"@{name}", StringComparison.OrdinalIgnoreCase) || address.EndsWith($".{name}", StringComparison.OrdinalIgnoreCase)))
            || (Digits(name).Length > 5 && Digits(name) == Digits(address)));
    }

    private static string Seal(Guid connectionId, string key) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"mailbox:{connectionId:N}")))[..SealLength];

    private static string Digits(string? text) => text is null ? string.Empty : string.Concat(text.Where(char.IsAsciiDigit));
}
