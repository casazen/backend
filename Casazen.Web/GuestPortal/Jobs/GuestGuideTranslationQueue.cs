using Casazen.Core.GuestPortal.Contracts;
using Casazen.Web.BackgroundJobs;
using Hangfire;

namespace Casazen.Web.GuestPortal.Jobs;

public sealed class GuestGuideTranslationQueue(IBackgroundJobClient jobs, ILogger<GuestGuideTranslationQueue> logger) : IGuestGuideTranslationQueue
{
    public void Queue(Guid orgId, Guid propertyId)
    {
        try
        {
            jobs.Enqueue<GuestGuideTranslationJob>(job => job.ExecuteAsync(orgId, propertyId, CancellationToken.None));
        }
        catch (Exception error)
        {
            logger.LogError(error, "Could not queue the translation of the guest guide of property {PropertyId}", propertyId);
        }
    }
}
