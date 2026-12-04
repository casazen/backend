using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Services;
using Hangfire;

namespace Casazen.Infrastructure.Jobs;

// Own retries instead of Hangfire's: after the last one the post is marked failed, so it never stays «in pubblicazione» and the host can
// publish it again.
public sealed class SocialPostPublishJob(MarketingSocialService social, IBackgroundTenantScope tenant, IBackgroundJobClient jobs)
{
    public const int MaxAttempts = 4;

    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution("SocialPostPublishJob:{1}", 300)]
    public async Task PublishAsync(Guid orgId, Guid postId, int attempt, CancellationToken ct)
    {
        tenant.EnterOrg(orgId);
        if (!await social.RunAsync(postId, ct)) return;
        if (attempt + 1 >= MaxAttempts)
        {
            await social.GiveUpAsync(postId, ct);
            return;
        }

        jobs.Schedule<SocialPostPublishJob>(j => j.PublishAsync(orgId, postId, attempt + 1, CancellationToken.None),
            TimeSpan.FromMinutes(Math.Pow(4, attempt + 1)));
    }
}
