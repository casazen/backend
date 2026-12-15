using Casazen.Core.Services;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

/// <summary>
/// Nightly retention of the activity log of the orgs (AM-02b, wave decision D17): the lines older than
/// <c>OrgTeam:ActivityRetentionMonths</c> (12 months by default, to be confirmed with the legal advisor) are deleted, for every
/// org. All the decisions and the lock are in <see cref="IOrgActivityRetentionService"/>; this only runs it. Idempotent.
/// Context: <c>docs/documentazione-tecnica.md#2-workspace-identità-e-onboarding</c>, <c>docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura</c>.
/// </summary>
public class OrgActivityRetentionJob(IOrgActivityRetentionService retention)
{
    public const string RecurringJobId = "org-activity-retention";

    public const string Cron = "40 3 * * *";

    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public async Task ExecuteAsync() => await retention.RunAsync();
}
