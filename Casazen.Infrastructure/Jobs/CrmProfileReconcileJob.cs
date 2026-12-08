using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Jobs;

/// <summary>
/// Every night, after midnight in Rome, the totals of every CRM profile are computed again from the bookings (<see cref="CrmProfileReconciler"/>).
/// The sync every 15 minutes reacts to bookings that changed; a booking becomes a stay because its check-out date passed, with no change to see,
/// so without this pass a guest whose departure was never registered would stay «with a stay to come» for good.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Closed with the module (<see cref="CrmProfileSyncGate"/>), like the sync.</item>
/// <item>The orgs are read across tenants, ids only; each is reconciled in a scope of its own under its org. The first org of a run moves by one
/// every day, so a run stopped by <see cref="RunBudget"/> does not leave the same orgs out every night.</item>
/// </list>
/// </remarks>
[DisableConcurrentExecution(timeoutInSeconds: LockTimeoutSeconds)]
public class CrmProfileReconcileJob(
    AppDbContext db,
    IServiceScopeFactory scopeFactory,
    ICrmContactIndex contactIndex,
    IFeatureFlags featureFlags,
    TimeProvider timeProvider,
    ILogger<CrmProfileReconcileJob> logger)
{
    public const string RecurringJobId = "crm-profile-reconcile";
    public const string Cron = "20 0 * * *";
    public const int LockTimeoutSeconds = 300;

    public static readonly TimeSpan RunBudget = TimeSpan.FromMinutes(30);

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (!CrmProfileSyncGate.IsOpen(featureFlags, contactIndex))
        {
            logger.LogInformation("CRM reconcile skipped: Features:CrmMarketing is off or Crm:ContactIndexKey is not configured");
            return;
        }

        var started = timeProvider.GetTimestamp();
        bool OutOfTime() => timeProvider.GetElapsedTime(started) >= RunBudget;

        var orgs = await db.GuestCrmProfiles
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AsNoTracking()
            .Select(p => p.OrgId)
            .Distinct()
            .OrderBy(id => id)
            .ToListAsync(cancellationToken);
        var offset = orgs.Count == 0 ? 0 : timeProvider.TodayInRomeAsDateOnly().DayNumber % orgs.Count;

        int done = 0, failed = 0, updated = 0, moved = 0;
        var stopped = false;
        foreach (var orgId in orgs.Skip(offset).Concat(orgs.Take(offset)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (OutOfTime())
            {
                stopped = true;
                break;
            }

            try
            {
                var outcome = await CrmSyncScopes.ReconcileOrgAsync(scopeFactory, orgId, OutOfTime, cancellationToken);
                updated += outcome.ProfilesUpdated;
                moved += outcome.GuestsMoved + outcome.ContactsMoved + outcome.ProposalsMoved + outcome.ProposalsDropped;
                if (outcome.Completed)
                    done++;
                else
                    stopped = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                logger.LogWarning("CRM reconcile of org {OrgId} failed: {Error}; the next run retries it", orgId, CrmDatabaseErrors.Describe(ex));
            }
        }

        logger.LogInformation(
            "CRM reconcile: {Done} of {Orgs} orgs done, {Failed} failed, {Updated} profiles updated, {Moved} rows moved off merged profiles{Stopped}",
            done,
            orgs.Count,
            failed,
            updated,
            moved,
            stopped ? ", stopped by the time budget (the next run starts from another org)" : string.Empty);
    }
}
