using Casazen.Core.Entities;
using Casazen.Core.Marketing;
using Casazen.Core.Services;
using Hangfire;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Jobs;

/// <summary>
/// Hangfire job for scheduled campaign sends.
/// Re-evaluates segment recipients at send time to respect current consent/suppression status. It is the only way a campaign leaves, so it
/// is closed with the module: while <c>Features:CrmMarketing</c> is off the service sends nothing and the job ends without
/// a retry (<see cref="ICampaignService.SendCampaignAsync(Guid, CancellationToken)"/>).
/// </summary>
public class CampaignSendJob(ICampaignService campaignService, IBackgroundJobClient jobs, ILogger<CampaignSendJob> logger)
{
    public const int MaxAttempts = 3;

    // The lock is per campaign: a send of one org never waits behind the send of another.
    private const string LockResource = "CampaignSendJob:{0}";
    private const int LockSeconds = 1800;

    public static string Schedule(IBackgroundJobClient jobs, Campaign campaign, DateTime at)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(campaign);
        var (id, version) = (campaign.Id, campaign.ScheduleVersion);
        return jobs.Schedule<CampaignSendJob>(job => job.SendCampaignAsync(id, version, 0, CancellationToken.None), at);
    }

    // Jobs stored by Hangfire before the schedule versions keep their signature (it is resolved when they run) and are sent without the check.
    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(LockResource, LockSeconds)]
    public Task SendCampaignAsync(Guid campaignId, CancellationToken cancellationToken = default) =>
        SendCampaignAsync(campaignId, null, 0, cancellationToken);

    // Own retries instead of Hangfire's: after the last one the campaign is marked failed with its reason, instead of the job being deleted
    // while the campaign stays scheduled or «in invio».
    [AutomaticRetry(Attempts = 0)]
    [DisableConcurrentExecution(LockResource, LockSeconds)]
    public async Task SendCampaignAsync(Guid campaignId, int? scheduleVersion, int attempt, CancellationToken cancellationToken)
    {
        try
        {
            await campaignService.SendCampaignAsync(campaignId, scheduleVersion, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (attempt + 1 >= MaxAttempts)
            {
                logger.LogError(ex, "Campaign {CampaignId} not sent after {Attempts} attempts: it is marked failed", campaignId, attempt + 1);
                await campaignService.FailSendAsync(campaignId, scheduleVersion, CampaignSendErrors.SendFailed, CancellationToken.None);
                return;
            }

            logger.LogWarning(ex, "Campaign {CampaignId}: attempt {Attempt} of the send failed, retried later", campaignId, attempt + 1);
            jobs.Schedule<CampaignSendJob>(job => job.SendCampaignAsync(campaignId, scheduleVersion, attempt + 1, CancellationToken.None),
                TimeSpan.FromMinutes(5 * Math.Pow(4, attempt)));
        }
    }
}
