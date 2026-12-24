using Casazen.Core.Utilities;
using Casazen.Web.Dashboard.Jobs;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

public static partial class RecurringJobsRegistration
{
    private static void RegisterReportJobs(IRecurringJobManager recurringJobManager) =>
        recurringJobManager.AddOrUpdate<ReportEmailJob>(
            ReportEmailJob.RecurringJobId,
            job => job.OpenDueAsync(CancellationToken.None),
            ReportEmailJob.Cron,
            new RecurringJobOptions { TimeZone = RomeCalendar.TimeZone });
}
