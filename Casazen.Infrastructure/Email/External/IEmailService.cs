namespace Casazen.Infrastructure.External;

public sealed record EmailFile(string Name, string ContentType, byte[] Content);

/// <summary>Outcome of one email handed to the provider.</summary>
/// <param name="Success">The provider accepted the email.</param>
/// <param name="ErrorDetail">Short reason when not sent (no recipient data).</param>
/// <param name="Skipped">Not sent because the provider is not configured (Development/Testing only).</param>
/// <param name="IsTransient">The failure may succeed on retry (timeouts, rate limits, provider 5xx).</param>
public record EmailSendResult(bool Success, string? ErrorDetail = null, bool Skipped = false, bool IsTransient = false)
{
    public const string NotConfiguredDetail = "email_not_configured";

    public static EmailSendResult Sent() => new(true);

    public static EmailSendResult NotConfigured() => new(false, NotConfiguredDetail, Skipped: true);
}

/// <summary>
/// The single email sender of the application (implemented by <see cref="ResendEmailService"/>, configured through
/// <see cref="Email.EmailOptions"/>). Request handlers do not call it directly: they render a template
/// (<see cref="Email.Templates.EmailTemplates"/>) and queue it with <see cref="Email.IEmailQueue"/>; code already
/// running in a Hangfire job may send directly.
/// </summary>
public interface IEmailService
{
    Task<EmailSendResult> SendEmailAsync(string to, string subject, string htmlContent);

    Task<EmailSendResult> SendOnceAsync(string to, string subject, string htmlContent, string deliveryKey) =>
        SendEmailAsync(to, subject, htmlContent);

    /// <summary>
    /// The same email with an address that an answer goes to (<c>Reply-To</c>), for the one email whose sender is a visitor of the
    /// booking site writing to the host (DB-03b). The sender (<c>From</c>) never changes. A sender that cannot set it sends the
    /// email without (this default), so an implementation that does not know the header keeps working.
    /// </summary>
    Task<EmailSendResult> SendOnceWithFileAsync(string to, string subject, string htmlContent, EmailFile file, string deliveryKey) =>
        throw new NotSupportedException("This e-mail service sends no files.");

    Task<EmailSendResult> SendEmailAsync(string to, string subject, string htmlContent, string replyTo) =>
        SendEmailAsync(to, subject, htmlContent);

    /// <summary>
    /// The same email with the name of the host as the sender's display name (<c>From</c>) and, when there is one, the address an answer goes to
    /// (<c>Reply-To</c>), for the emails to a guest (NF-155, D3): the name of the host in front of the configured sender address, answers to the host. <b>Only the
    /// display name</b> changes: the address of the sender is always the configured one (a per-host address would need DNS verification per host).
    /// A sender that cannot set the display name sends the email without it (this default), so an implementation that does not know it keeps working.
    /// </summary>
    Task<EmailSendResult> SendEmailAsync(string to, string subject, string htmlContent, string? replyTo, string? fromName) =>
        string.IsNullOrWhiteSpace(replyTo)
            ? SendEmailAsync(to, subject, htmlContent)
            : SendEmailAsync(to, subject, htmlContent, replyTo);

    Task<EmailSendResult> SendCampaignEmailAsync(string to, string subject, string htmlContent,
        IReadOnlyDictionary<string, string> headers, string? fromName, Guid deliveryId, string? replyTo) =>
        SendEmailWithHeadersAsync(to, subject, htmlContent, headers);

    Task<EmailSendResult> SendEmailWithHeadersAsync(
        string to,
        string subject,
        string htmlContent,
        IReadOnlyDictionary<string, string> headers) =>
        SendEmailAsync(to, subject, htmlContent);

    Task<EmailSendResult> SendEmailWithHeadersAsync(
        string to,
        string subject,
        string htmlContent,
        IReadOnlyDictionary<string, string> headers,
        string? replyTo,
        string? fromName,
        string? idempotencyKey) =>
        SendEmailWithHeadersAsync(to, subject, htmlContent, headers);
}
