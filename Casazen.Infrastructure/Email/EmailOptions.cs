using System.Net.Mail;
using Casazen.Core.Utilities;

namespace Casazen.Infrastructure.Email;

/// <summary>
/// Configuration of the transactional email provider (section <c>Email</c>; on Railway <c>Email__Provider</c>,
/// <c>Email__ApiKey</c>, <c>Email__FromAddress</c>, <c>Email__FromName</c>). There is no default sender in code: the
/// sender must be an address of a domain verified on the provider (context <c>docs/documentazione-tecnica.md#13-inbox-crm-e-marketing</c>).
/// </summary>
public sealed class EmailOptions
{
    public const string SectionName = "Email";

    public const string ResendProvider = "Resend";

    public const string LegacyResendApiKeyKey = "Email:ResendApiKey";

    public string Provider { get; set; } = ResendProvider;

    public string? ApiKey { get; set; }

    public string? FromAddress { get; set; }

    public string FromName { get; set; } = "CasaZen";

    /// <summary>
    /// The Resend account campaigns are sent from (<c>Email__MarketingApiKey</c>, <c>Email__MarketingFromAddress</c>), apart from the
    /// transactional one: Resend keeps one suppression list per account, so a spam report or a bounce on a campaign would otherwise also stop the
    /// check-in, booking and portal e-mails of that guest, for every host. Without both values campaigns fall back to the transactional account.
    /// </summary>
    public string? MarketingApiKey { get; set; }

    public string? MarketingFromAddress { get; set; }

    /// <summary>
    /// Test-only: base URL of a Resend-compatible mail catcher (<c>Email__ApiUrl</c>), used by the ephemeral stack of the
    /// Golden Journey L3 (FN-03) so no email leaves the runner. Empty = the real Resend API. Refused outside Development
    /// and Testing by <see cref="EmailOptionsValidator"/>, so it can never redirect production email.
    /// </summary>
    public string? ApiUrl { get; set; }

    public bool IsConfigured =>
        string.Equals(Provider, ResendProvider, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(ApiKey)
        && IsValidAddress(FromAddress);

    // The example variable files carry placeholders that look like a key and an address (re_YOUR_…, news@YOUR_…): copied as they are, they must
    // leave campaigns on the transactional account instead of sending every campaign with a token Resend refuses.
    public bool IsMarketingAccountConfigured =>
        IsConfigured
        && !ConfigurationPlaceholder.IsMissing(MarketingApiKey) && MarketingApiKey!.Trim().StartsWith("re_", StringComparison.Ordinal)
        && !ConfigurationPlaceholder.IsMissing(MarketingFromAddress) && IsValidAddress(MarketingFromAddress);

    internal static bool IsValidAddress(string? address) =>
        !string.IsNullOrWhiteSpace(address)
        && MailAddress.TryCreate(address.Trim(), out var parsed)
        && string.IsNullOrEmpty(parsed.DisplayName)
        && string.Equals(parsed.Address, address.Trim(), StringComparison.OrdinalIgnoreCase);
}
