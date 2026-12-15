using Casazen.Core.Services;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

/// <summary>
/// Daily alert to the hosts of properties without a valid CIN (CO-20, A5-31), each stage at most once per property
/// (<see cref="ICinDeadlineAlertService"/>). Runs after the nightly compliance check (<see cref="PropertyComplianceCheckJob"/>,
/// 04:00), so a published property that lost its CIN is already suspended and its host has the CO-06 email only.
/// Context: <c>docs/documentazione-tecnica.md#8-adempimenti-imposta-e-archivio</c>, <c>docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura</c>.
/// </summary>
public class CinDeadlineAlertJob(ICinDeadlineAlertService cinDeadlineAlertService)
{
    public const string RecurringJobId = "cin-deadline-alert";

    public const string Cron = "0 8 * * *";

    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public async Task ExecuteAsync() => await cinDeadlineAlertService.RunAsync();
}
