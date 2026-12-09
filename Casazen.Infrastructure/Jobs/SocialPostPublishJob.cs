using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Services;
using Hangfire;

namespace Casazen.Infrastructure.Jobs;

// Own retries instead of Hangfire's: after the last one the post is marked failed, so it never stays «in pubblicazione» and the host can
// publish it again. A wait that does not count (an Instagram container still processing, a check of what was posted) keeps the attempt.
public sealed class SocialPostPublishJob(MarketingSocialService social, IBackgroundTenantScope tenant, IBackgroundJobClient jobs)
{
    public const int MaxAttempts = 4;
    private static readonly TimeSpan LongestWait = TimeSpan.FromHours(24);

    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution("SocialPostPublishJob:{1}", 300)]
    public async Task PublishAsync(Guid orgId, Guid postId, int attempt, CancellationToken ct)
    {
        tenant.EnterOrg(orgId);
        var outcome = await social.RunAsync(postId, ct);
        if (!outcome.RunAgain) return;
        if (!outcome.CountsAsAttempt)
        {
            jobs.Schedule<SocialPostPublishJob>(j => j.PublishAsync(orgId, postId, attempt, CancellationToken.None),
                outcome.After ?? TimeSpan.FromMinutes(1));
            return;
        }

        if (outcome.After > LongestWait)
        {
            await social.GiveUpAsync(postId, ct, "meta_rate_limited");
            return;
        }

        if (attempt + 1 >= MaxAttempts)
        {
            await social.GiveUpAsync(postId, ct);
            return;
        }

        var backoff = TimeSpan.FromMinutes(Math.Pow(4, attempt + 1));
        jobs.Schedule<SocialPostPublishJob>(j => j.PublishAsync(orgId, postId, attempt + 1, CancellationToken.None),
            outcome.After > backoff ? outcome.After.Value : backoff);
    }
}
