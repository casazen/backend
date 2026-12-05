using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Jobs;

public interface IWhatsAppWebhookQueue
{
    Task EnqueueAsync(byte[] body, CancellationToken ct);
}

// The payload carries the words and the numbers of the contacts: it waits in the queue encrypted, never in clear.
public sealed class WhatsAppWebhookQueue(IBackgroundJobClient jobs, IDataProtectionProvider protection) : IWhatsAppWebhookQueue
{
    internal const string Purpose = "Casazen.WhatsApp.WebhookPayload.v1";

    public Task EnqueueAsync(byte[] body, CancellationToken ct)
    {
        var sealedBody = Convert.ToBase64String(protection.CreateProtector(Purpose).Protect(body));
        jobs.Enqueue<WhatsAppWebhookJob>(job => job.RunAsync(sealedBody, CancellationToken.None));
        return Task.CompletedTask;
    }
}

public class WhatsAppWebhookJob(WhatsAppWebhookProcessor processor, IDataProtectionProvider protection, IBackgroundJobClient jobs,
    ILogger<WhatsAppWebhookJob> logger)
{
    // Every event is idempotent on Meta's message id, so a retry after a partial run adds nothing twice.
    [AutomaticRetry(Attempts = 5, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    public async Task RunAsync(string sealedBody, CancellationToken cancellationToken)
    {
        var body = protection.CreateProtector(WhatsAppWebhookQueue.Purpose).Unprotect(Convert.FromBase64String(sealedBody));
        var media = await processor.ProcessAsync(body, cancellationToken);
        foreach (var messageId in media)
            jobs.Enqueue<WhatsAppMediaJob>(job => job.StoreAsync(messageId, CancellationToken.None));
        logger.LogInformation("WhatsApp webhook processed: {MediaCount} files to copy", media.Count);
    }
}

public class WhatsAppMediaJob(WhatsAppMediaService media, ILogger<WhatsAppMediaJob> logger)
{
    [AutomaticRetry(Attempts = 6, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    [DisableConcurrentExecution("WhatsAppMediaJob.StoreAsync:{0}", 600)]
    public async Task StoreAsync(Guid messageId, CancellationToken cancellationToken)
    {
        var outcome = await media.StoreAsync(messageId, cancellationToken);
        if (outcome == WhatsAppMediaOutcome.Unavailable)
            throw new InvalidOperationException($"The file of WhatsApp message {messageId} could not be copied yet.");
        logger.LogInformation("WhatsApp media of message {MessageId}: {Outcome}", messageId, outcome);
    }
}
