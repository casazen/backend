using Casazen.Core.Services;
using Hangfire;

namespace Casazen.Web.BackgroundJobs;

/// <summary>
/// Hourly work on the invitations to an org (AM-02): the reminder of the third day (with a fresh link), the expiry of the
/// invitations nobody accepted (the inviter gets a note), and the deletion of the closed ones, with the name and the email
/// of the invitee, once the retention has passed. All the decisions and the locks are in
/// <see cref="IOrgInvitationMaintenanceService"/>; this only runs it. Context: <c>docs/documentazione-tecnica.md#2-workspace-identità-e-onboarding</c>,
/// <c>docs/documentazione-tecnica.md#17-dati-sicurezza-e-infrastruttura</c>.
/// </summary>
public class OrgInvitationMaintenanceJob(IOrgInvitationMaintenanceService maintenance)
{
    public const string RecurringJobId = "org-invitation-maintenance";

    public const string Cron = "10 * * * *";

    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public async Task ExecuteAsync() => await maintenance.RunAsync();
}
