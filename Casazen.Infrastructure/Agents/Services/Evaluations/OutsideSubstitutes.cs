using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Http;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>In a round these take the place of the ways out of the application: the work goes on as if the message had left.</summary>
internal sealed class KeptEmails(OutsideLedger ledger) : IEmailQueue
{
    public bool Enqueue(string? to, EmailContent content, string template)
    {
        ledger.Keep(OutsideLedger.Email);
        return !string.IsNullOrWhiteSpace(to);
    }
}

internal sealed class KeptPushes(OutsideLedger ledger) : IPushNotificationService
{
    public bool Enqueue(string deliveryKey, PushAudience audience, PushNotificationPayload payload)
    {
        ledger.Keep(OutsideLedger.Push);
        return true;
    }
}

internal sealed class KeptWebhooks(OutsideLedger ledger) : IAgentWebhookSender
{
    public Task<AgentWebhookAnswer> SendAsync(AgentWebhookMessage message, CancellationToken ct)
    {
        ledger.Keep(OutsideLedger.Webhook);
        return Task.FromResult(new AgentWebhookAnswer(AgentWebhookOutcome.Delivered, 200));
    }
}

/// <summary>A job of a round must not reach the queue of the application, whose workers would look for its data among the real ones.</summary>
internal sealed class KeptJobs(OutsideLedger ledger) : IBackgroundJobClient, IRecurringJobManager
{
    public string Create(Job job, IState state)
    {
        ledger.Keep(OutsideLedger.Job);
        return Guid.NewGuid().ToString("N");
    }

    public bool ChangeState(string jobId, IState state, string expectedState) => true;

    public void AddOrUpdate(string recurringJobId, Job job, string cronExpression, RecurringJobOptions options) => ledger.Keep(OutsideLedger.Job);

    public void Trigger(string recurringJobId) => ledger.Keep(OutsideLedger.Job);

    public void RemoveIfExists(string recurringJobId) => ledger.Keep(OutsideLedger.Job);
}

internal sealed class ClosedAddresses(OutsideLedger ledger) : ISafeExternalHttpClient
{
    private static readonly IReadOnlyCollection<int> Ports = new SafeExternalHttpOptions().EffectiveAllowedPorts;

    public bool TryValidateUrl(string? url, [NotNullWhen(true)] out Uri? uri) => ExternalUrlPolicy.TryParse(url, Ports, out uri);

    public Task<string> GetStringAsync(string url, CancellationToken cancellationToken = default)
    {
        ledger.Keep(OutsideLedger.Network);
        throw new OutsideBlockedException();
    }
}

internal sealed class FilesInMemory : IFileStorage
{
    private readonly ConcurrentDictionary<(StorageBucket Bucket, string Key), byte[]> _files = new();

    public async Task PutAsync(StorageBucket bucket, string key, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, cancellationToken);
        _files[(bucket, key)] = copy.ToArray();
    }

    public Task<Stream?> OpenReadAsync(StorageBucket bucket, string key, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream?>(_files.TryGetValue((bucket, key), out var file) ? new MemoryStream(file, writable: false) : null);

    public Task<bool> ExistsAsync(StorageBucket bucket, string key, CancellationToken cancellationToken = default) => Task.FromResult(_files.ContainsKey((bucket, key)));

    public Task DeleteAsync(StorageBucket bucket, string key, CancellationToken cancellationToken = default)
    {
        _files.TryRemove((bucket, key), out _);
        return Task.CompletedTask;
    }

    public string GetPublicUrl(string key) => $"https://files.example.com/{key}";

    public string? TryGetPublicKey(string url) => null;

    public Task<Uri?> GetSignedReadUrlAsync(string key, TimeSpan lifetime, string? downloadFileName, CancellationToken cancellationToken = default) => Task.FromResult<Uri?>(null);
}
