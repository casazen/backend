using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The facts come from the services the page «Chiusura mensile» reads (the tax reconciliation, the F24, the annual data, the readiness of the month), so the bell never says
/// something the page does not show. Who is told is asked to <see cref="INotificationPreferenceService"/>, like every path that tells a host: the alerts go only to the bell,
/// because the app has no screen of the close, so no phone is pushed and no email is sent.
/// </summary>
public sealed class OwnerCloseDeadlineAlertService(
    AppDbContext db,
    IOwnerPayoutService payouts,
    IOwnerAccountingService accounting,
    INotificationPreferenceService preferences,
    IInAppNotificationPublisher publisher,
    IFeatureFlags featureFlags,
    TimeProvider clock,
    ILogger<OwnerCloseDeadlineAlertService> logger) : IOwnerCloseDeadlineAlertService
{
    // The months of owner accounting that make an org a candidate for the reminder of the close: an org that posted none of them has stopped keeping the accounts of its owners.
    private const int ActiveMonths = 3;

    public async Task<IReadOnlyList<Guid>> CandidateOrganizationsAsync(DateOnly today, CancellationToken cancellationToken = default)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.OwnerCloseDeadlineAlerts))
            return [];

        var (year, month) = OwnerCloseDeadlines.PreviousMonth(today);
        var candidates = db.TaxObligationEvidence.AsNoTracking()
            .Where(OwnerPayoutService.IsItalianRule)
            .Where(e => e.Decision == TaxDecision.Applicable && e.PeriodYear == year && e.PeriodMonth == month)
            .Select(e => e.OrgId)
            .Union(db.F24Records.AsNoTracking().Where(f => f.ReferenceYear == year && f.ReferenceMonth == month).Select(f => f.OrgId));

        if (OwnerCloseDeadlines.CuInSeason(today))
        {
            candidates = candidates.Union(db.TaxObligationEvidence.AsNoTracking()
                .Where(OwnerPayoutService.IsItalianRule)
                .Where(e => e.Decision == TaxDecision.Applicable && e.PeriodYear == today.Year - 1)
                .Select(e => e.OrgId));
        }

        if (OwnerCloseDeadlines.CloseReminderInSeason(today))
        {
            var first = new DateOnly(year, month, 1).AddMonths(1 - ActiveMonths);
            var from = first.Year * 100 + first.Month;
            var to = year * 100 + month;
            candidates = candidates.Union(db.OwnerLedgerEntries.AsNoTracking()
                .Where(e => e.PeriodYear * 100 + e.PeriodMonth >= from && e.PeriodYear * 100 + e.PeriodMonth <= to)
                .Select(e => e.OrgId));
        }

        return await db.Orgs.AsNoTracking()
            .Where(o => o.IsActive && candidates.Contains(o.Id))
            .OrderBy(o => o.Id)
            .Select(o => o.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<int> AlertAsync(Guid orgId, DateOnly today, CancellationToken cancellationToken = default)
    {
        if (!featureFlags.IsEnabled(FeatureFlags.OwnerCloseDeadlineAlerts))
            return 0;

        var facts = await FactsAsync(orgId, today, cancellationToken);
        var alerts = OwnerCloseDeadlines.Due(orgId, today, facts);
        if (alerts.Count == 0)
            return 0;

        // The F24 and the Certificazione Unica are fiscal deadlines set by law, and the close of the month is what feeds the F24 due on the 16th: all of them follow the
        // choice a person made for the legal deadlines. With no property the audience is the administrators of the org, the only ones who open the close.
        var people = await preferences.ResolveAsync(new NotificationEventContext(orgId, NotificationEventType.LegalDeadline, PropertyId: null), cancellationToken);
        var written = 0;
        foreach (var person in people.Where(p => p.NowChannels.HasFlag(NotificationChannels.CounterOnly)))
        {
            foreach (var alert in alerts)
            {
                if (await WriteAsync(orgId, person.UserId, alert, cancellationToken))
                    written++;
            }
        }

        logger.LogInformation(
            "Owner close deadlines of org {OrgId} on {Today}: {Types}, {Written} notifications written",
            orgId,
            today,
            string.Join(',', alerts.Select(a => a.Type)),
            written);
        return written;
    }

    // The bell keeps only the type and the org: it writes its own sentence from the type, in the language of each person, and finds the month from the day it was written.
    private async Task<bool> WriteAsync(Guid orgId, string userId, OwnerCloseAlert alert, CancellationToken cancellationToken)
    {
        if (await db.InAppNotifications.AsNoTracking()
            .AnyAsync(n => n.OrgId == orgId && n.UserId == userId && n.DeliveryKey == alert.DeliveryKey, cancellationToken))
            return false;

        var notification = new InAppNotification
        {
            OrgId = orgId,
            UserId = userId,
            Type = alert.Type,
            EntityId = orgId,
            DeliveryKey = alert.DeliveryKey,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.InAppNotifications.Add(notification);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException error) when (OrgTeamAccess.IsUniqueViolation(error, InAppNotification.OncePerEventAndUserIndexName))
        {
            db.Entry(notification).State = EntityState.Detached;
            return false;
        }

        await publisher.PublishAsync(userId, alert.Type, orgId, cancellationToken);
        return true;
    }

    private async Task<OwnerCloseDeadlineFacts> FactsAsync(Guid orgId, DateOnly today, CancellationToken cancellationToken)
    {
        var (year, month) = OwnerCloseDeadlines.PreviousMonth(today);
        var reconciliation = await payouts.ReconcileAsync(orgId, year, cancellationToken);
        var monthRow = reconciliation.Months.FirstOrDefault(m => m.Month == month);
        var f24 = await db.F24Records.AsNoTracking()
            .Where(f => f.OrgId == orgId && f.ReferenceYear == year && f.ReferenceMonth == month)
            .Select(f => new { f.PaidAt, f.FilingState })
            .FirstOrDefaultAsync(cancellationToken);

        var yearWithholding = 0m;
        var cuFiled = false;
        if (OwnerCloseDeadlines.CuInSeason(today))
        {
            var previousYear = today.Year - 1;
            var yearReconciliation = previousYear == year ? reconciliation : await payouts.ReconcileAsync(orgId, previousYear, cancellationToken);
            yearWithholding = yearReconciliation.ObligationsTotal;
            var annual = await payouts.GetAnnualDatasetAsync(orgId, previousYear, cancellationToken);
            cuFiled = IsFiled(annual?.FilingState);
        }

        var stillOpen = 0;
        if (OwnerCloseDeadlines.CloseReminderInSeason(today))
        {
            var readiness = await accounting.GetReadinessAsync(orgId, year, month, cancellationToken);
            stillOpen = readiness.Owners.Count(o => o.Status != OwnerClosePeriodStatus.Closed);
        }

        return new OwnerCloseDeadlineFacts(
            monthRow?.Obligations ?? 0m,
            f24 is not null,
            f24 is not null && (f24.PaidAt is not null || IsFiled(f24.FilingState)),
            yearWithholding,
            cuFiled,
            stillOpen);
    }

    private static bool IsFiled(TaxFilingState? state) => state is TaxFilingState.Submitted or TaxFilingState.Accepted;
}
