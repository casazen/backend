using Casazen.Core.Utilities;
using Casazen.Infrastructure.Email;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Resend;

namespace Casazen.Infrastructure.External;

/// <summary>
/// Sends email through the Resend HTTP API (HTTPS 443, works on every Railway plan) with the sender configured in
/// <see cref="EmailOptions"/>: the sender is never rewritten. Setup, domain verification (SPF/DKIM) and Railway
/// variables: <c>docs/documentazione-tecnica.md#13-inbox-crm-e-marketing</c>.
/// </summary>
public sealed class ResendEmailService(
    IResend resend,
    IOptions<EmailOptions> options,
    ILogger<ResendEmailService> logger,
    [FromKeyedServices(ResendEmailService.MarketingAccount)] IResend? marketingResend = null) : IEmailService
{
    public const string MarketingAccount = "marketing";

    public Task<EmailSendResult> SendEmailAsync(string to, string subject, string htmlContent) =>
        SendAsync(to, subject, htmlContent, replyTo: null);

    public Task<EmailSendResult> SendEmailAsync(string to, string subject, string htmlContent, string replyTo) =>
        SendAsync(to, subject, htmlContent, replyTo);

    public Task<EmailSendResult> SendEmailAsync(string to, string subject, string htmlContent, string? replyTo, string? fromName) =>
        SendAsync(to, subject, htmlContent, replyTo, headers: null, fromName);

    public Task<EmailSendResult> SendOnceAsync(string to, string subject, string htmlContent, string deliveryKey) =>
        SendAsync(to, subject, htmlContent, replyTo: null, idempotencyKey: deliveryKey);

    public Task<EmailSendResult> SendOnceWithFileAsync(string to, string subject, string htmlContent, EmailFile file, string deliveryKey) =>
        SendAsync(to, subject, htmlContent, replyTo: null, idempotencyKey: deliveryKey, file: file);

    public Task<EmailSendResult> SendEmailWithHeadersAsync(
        string to,
        string subject,
        string htmlContent,
        IReadOnlyDictionary<string, string> headers) =>
        SendAsync(to, subject, htmlContent, replyTo: null, headers);

    public Task<EmailSendResult> SendEmailWithHeadersAsync(
        string to,
        string subject,
        string htmlContent,
        IReadOnlyDictionary<string, string> headers,
        string? replyTo,
        string? fromName,
        string? idempotencyKey) =>
        SendAsync(to, subject, htmlContent, replyTo, headers, fromName, idempotencyKey: idempotencyKey, promotional: true);

    public Task<EmailSendResult> SendCampaignEmailAsync(string to, string subject, string htmlContent,
        IReadOnlyDictionary<string, string> headers, string? fromName, Guid deliveryId, string? replyTo) =>
        SendAsync(to, subject, htmlContent, replyTo, headers, fromName, deliveryId);

    private async Task<EmailSendResult> SendAsync(
        string to,
        string subject,
        string htmlContent,
        string? replyTo,
        IReadOnlyDictionary<string, string>? headers = null,
        string? fromName = null, Guid? deliveryId = null, string? idempotencyKey = null, bool promotional = false,
        EmailFile? file = null)
    {
        var settings = options.Value;
        if (!settings.IsConfigured)
        {
            logger.LogWarning(
                "Email not sent: the email provider is not configured (Email__ApiKey, Email__FromAddress). Subject: {Subject}",
                subject);
            return EmailSendResult.NotConfigured();
        }

        try
        {
            // A routine promotion has no delivery id. It still leaves from the marketing account, like a campaign: Resend keeps one
            // suppression list per account, and a complaint or a hard bounce must not stop that guest's check-in and booking mail.
            var marketingAccount = (deliveryId.HasValue || promotional) && marketingResend is not null && settings.IsMarketingAccountConfigured;
            var client = marketingAccount ? marketingResend! : resend;
            var message = BuildMessage(settings, to, subject, htmlContent, replyTo, headers, fromName,
                marketingAccount ? settings.MarketingFromAddress : null);
            if (file is not null)
                message.Attachments = [new EmailAttachment { Filename = file.Name, ContentType = file.ContentType, Content = file.Content }];
            // The tag is the only way back from a Resend event to the delivery. Resend's open and click tracking must stay off: it is a
            // setting of the sending domain, so it would add a pixel to, and rewrite the links of, every e-mail of that domain.
            if (deliveryId.HasValue)
                message.Tags = [new EmailTag { Name = "campaign_delivery", Value = deliveryId.Value.ToString("N") }];
            var idempotency = deliveryId is { } key ? $"marketing/{key:N}" : idempotencyKey;
            var response = idempotency is not null
                ? await client.EmailSendAsync(idempotency, message)
                : await client.EmailSendAsync(message);
            if (response.Success)
            {
                logger.LogInformation("Email sent via Resend (id={EmailId})", response.Content);
                return EmailSendResult.Sent();
            }

            return Failure(response.Exception);
        }
        catch (ResendException ex)
        {
            return Failure(ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException)
        {
            logger.LogWarning(ex, "Resend API unreachable");
            return new EmailSendResult(false, Truncate(ex.Message), IsTransient: true);
        }
    }

    /// <summary>
    /// The message handed to Resend: the configured sender, unchanged. <paramref name="replyTo"/>, when given, is only the address an
    /// answer goes to (the host's answer to a visitor of the booking site); it never replaces the sender. <paramref name="headers"/>, when
    /// given, are added as they are (the <c>List-Unsubscribe</c> pair of a campaign). <paramref name="fromName"/>, when given, is the name of
    /// the host an email to a guest is sent in (E50/F01/US03/T01, NF-155): it replaces <b>only the display name</b> of the sender, cleaned
    /// (<see cref="GuestEmailBranding.CleanName"/>: no quote, no bracket, no control character, at most 64 characters), and a name that is nothing
    /// after the cleaning leaves the configured one. The <b>address</b> of the sender is always <c>Email:FromAddress</c>, or
    /// <c>Email:MarketingFromAddress</c> (<paramref name="fromAddress"/>) for commercial mail sent from the marketing account.
    /// </summary>
    public static EmailMessage BuildMessage(
        EmailOptions settings,
        string to,
        string subject,
        string htmlContent,
        string? replyTo = null,
        IReadOnlyDictionary<string, string>? headers = null,
        string? fromName = null,
        string? fromAddress = null)
    {
        var message = new EmailMessage
        {
            From = new EmailAddress
            {
                Email = (fromAddress ?? settings.FromAddress)!.Trim(),
                DisplayName = GuestEmailBranding.CleanName(fromName)
                    ?? (string.IsNullOrWhiteSpace(settings.FromName) ? null : settings.FromName.Trim()),
            },
            To = to,
            Subject = subject,
            HtmlBody = htmlContent,
        };

        if (!string.IsNullOrWhiteSpace(replyTo))
            message.ReplyTo = replyTo.Trim();

        if (headers is { Count: > 0 })
            message.Headers = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);

        return message;
    }

    private EmailSendResult Failure(ResendException? ex)
    {
        if (ex is null)
        {
            logger.LogError("Resend API call failed without details");
            return new EmailSendResult(false, "resend_error", IsTransient: true);
        }

        // Resend refuses a known idempotency key with another payload for 24 hours (the footer changed between two attempts): a retry
        // would only repeat the refusal.
        var transient = ex.IsTransient && ex.ErrorType != ErrorType.InvalidIdempotentRequest;
        var detail = LogRedaction.MaskEmails(ex.Message);
        logger.LogError(
            "Resend API call failed: {ErrorType} (HTTP {StatusCode}, transient={IsTransient}): {Error}",
            ex.ErrorType,
            (int?)ex.StatusCode,
            transient,
            detail);
        return new EmailSendResult(false, Truncate($"{ex.ErrorType}: {ex.Message}"), IsTransient: transient);
    }

    /// <summary>
    /// The detail travels to the email queue logs and to the Hangfire retry message: bounded, without addresses.
    /// </summary>
    private static string Truncate(string value)
    {
        var masked = LogRedaction.MaskEmails(value);
        return masked.Length > 200 ? masked[..200] : masked;
    }
}
