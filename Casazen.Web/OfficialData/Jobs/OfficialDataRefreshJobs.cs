using Casazen.Core.Services;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

/// <summary>
/// One-shot Hangfire job: ensure the official MEF profile of a comune after a property is created or its ISTAT
/// code changes. Failure of the enqueue does not block the HTTP request; the monthly job retries later.
/// </summary>
public class ComuneOfficialProfileJob(IComuneOfficialProfileService profiles)
{
    [DisableConcurrentExecution("ComuneOfficialProfileJob.EnsureAsync:{0}", JobLockTimeouts.DefaultSeconds)]
    public Task EnsureAsync(string istatCode, CancellationToken cancellationToken) =>
        profiles.EnsureAsync(istatCode, cancellationToken);
}

/// <summary>
/// Daily check of the official ISTAT comuni file, the Alloggiati Web code tables and the tourist-tax pages of the
/// configured pilot comuni (RS-6, RS-7, CO-12). Downloads from institutional URLs only; never invents amounts.
/// </summary>
public class OfficialReferenceDataRefreshJob(IOfficialReferenceDataRefreshService refresh)
{
    public const string RecurringJobId = "official-reference-data-refresh";

    /// <summary>04:30 UTC every day: ISTAT publishes after territorial changes, Alloggiati tables are small.</summary>
    public const string Cron = "30 4 * * *";

    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public Task ExecuteAsync() => refresh.RefreshAsync(CancellationToken.None);
}

public class ComuneOfficialProfileRefreshJob(IComuneOfficialProfileService profiles)
{
    public const string RecurringJobId = "comune-official-profile-refresh";

    /// <summary>01 of every month at 05:00 UTC: after the daily ISTAT/Alloggiati job, only on already profiled comuni.</summary>
    public const string Cron = "0 5 1 * *";

    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public Task ExecuteAsync() => profiles.RefreshAllAsync(CancellationToken.None);
}
