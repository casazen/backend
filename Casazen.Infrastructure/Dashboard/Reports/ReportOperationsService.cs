using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class ReportOperationsService(
    AppDbContext db, IComplianceArchiveService compliance, TimeProvider? timeProvider = null) : IReportOperationsService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    private static readonly ServiceRequestStatus[] DoneStatuses = [ServiceRequestStatus.Completato, ServiceRequestStatus.Pagato];

    private static readonly ServiceDisputeStatus[] OpenDisputeStatuses = [ServiceDisputeStatus.AwaitingSupplier, ServiceDisputeStatus.AwaitingDecision];

    private sealed record PeriodFacts(
        IReadOnlyList<ReportCleaningTurn> Turns,
        IReadOnlyList<ReportSupplierJob> Jobs,
        IReadOnlyList<ReportFiling> Filings,
        IReadOnlyList<ReportDoneAction> Done,
        int Disputes);

    public async Task<ReportOperationsView> GetAsync(ReportSuiteContext context, bool amountsHidden, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var now = _clock.GetUtcNow().UtcDateTime;
        var days = ReportPeriod.Of(context.Period);
        var facts = await FactsAsync(context, days, ct);
        var previous = context.Comparison is { } comparison ? await FactsAsync(context, ReportPeriod.Of(comparison), ct) : null;
        var openDisputes = await DisputesOf(context).CountAsync(d => OpenDisputeStatuses.Contains(d.Status), ct);
        return new ReportOperationsView(
            FiguresOf(facts, now),
            previous is null ? null : FiguresOf(previous, now),
            openDisputes,
            ReportOperationRules.SuppliersOf(facts.Jobs, context.Currency, amountsHidden),
            ReportOperationRules.StaysOf(facts.Filings, now),
            ReportOperationRules.PeriodsOf(facts.Filings, ReportFilingKind.Istat, now),
            ReportOperationRules.PeriodsOf(facts.Filings, ReportFilingKind.TouristTax, now),
            ReportOperationRules.ByMonth(facts.Done, days),
            amountsHidden);
    }

    private static ReportOperationFigures FiguresOf(PeriodFacts facts, DateTime nowUtc)
    {
        var alloggiati = ReportOperationRules.StaysOf(facts.Filings, nowUtc);
        return new ReportOperationFigures(
            ReportOperationRules.CleaningOnTimeRate(facts.Turns),
            facts.Turns.Count(t => t.NextArrivalAt is not null),
            ReportMath.Ratio(alloggiati.OnTime, alloggiati.Total),
            alloggiati.Total,
            ReportOperationRules.MedianAnswerMinutes(facts.Jobs),
            facts.Disputes,
            facts.Done.Count(a => a.ByCasaZen),
            facts.Done.Count(a => !a.ByCasaZen));
    }

    private async Task<PeriodFacts> FactsAsync(ReportSuiteContext context, ReportPeriod days, CancellationToken ct)
    {
        var from = RomeCalendar.StartOfDayUtc(days.From);
        var until = RomeCalendar.StartOfDayUtc(days.To.AddDays(1));
        return new PeriodFacts(
            await TurnsAsync(context, from, until, ct),
            await JobsAsync(context, from, until, ct),
            await FilingsAsync(context, days, ct),
            await DoneAsync(context, from, until, ct),
            await DisputesOf(context).CountAsync(d => d.OpenedAt >= from && d.OpenedAt < until, ct));
    }

    private IQueryable<ServicePaymentDispute> DisputesOf(ReportSuiteContext context)
    {
        var requests = RequestsOf(context);
        return db.ServicePaymentDisputes.AsNoTracking().Where(d => requests.Any(r => r.Id == d.ServiceRequestId));
    }

    private IQueryable<ServiceRequest> RequestsOf(ReportSuiteContext context)
    {
        var orgId = context.Scope.OrgId;
        var ids = context.PropertyIds;
        return db.ServiceRequests.AsNoTracking()
            .OnlyVisibleToHost()
            .Where(r => r.OrgId == orgId && r.RentalContext != ServiceRequestRentalContext.Showcase
                && r.PropertyId != null && ids.Contains(r.PropertyId.Value));
    }

    private async Task<IReadOnlyList<ReportCleaningTurn>> TurnsAsync(ReportSuiteContext context, DateTime from, DateTime until, CancellationToken ct)
    {
        var orgId = context.Scope.OrgId;
        var ids = context.PropertyIds;
        var bySuppliers = await RequestsOf(context)
            .Where(r => r.Category == ServiceCategories.Cleaning && DoneStatuses.Contains(r.Status) && r.BookingId != null
                && r.CompletedAt >= from && r.CompletedAt < until)
            .Select(r => new { PropertyId = r.PropertyId!.Value, BookingId = r.BookingId!.Value, At = r.CompletedAt!.Value })
            .ToListAsync(ct);
        var byTeam = await db.InternalActivities.AsNoTracking()
            .Where(a => a.OrgId == orgId && a.Action == null && a.PropertyId != null && ids.Contains(a.PropertyId.Value) && a.BookingId != null
                && a.ActivityType == InternalActivity.CleaningActivityType && a.Status == InternalActivity.StatusCompleted
                && a.CompletedAt >= from && a.CompletedAt < until)
            .Select(a => new { PropertyId = a.PropertyId!.Value, BookingId = a.BookingId!.Value, At = a.CompletedAt!.Value })
            .ToListAsync(ct);
        var cleanings = bySuppliers.Concat(byTeam).ToList();
        if (cleanings.Count == 0)
            return [];

        var bookingIds = cleanings.Select(c => c.BookingId).Distinct().ToList();
        var departures = await db.ReportBookings(context)
            .Where(b => bookingIds.Contains(b.Id))
            .Select(b => new { b.Id, b.CheckOutDate })
            .ToDictionaryAsync(b => b.Id, b => b.CheckOutDate, ct);
        if (departures.Count == 0)
            return [];

        var earliest = departures.Values.Min();
        var arrivals = (await db.ReportBookings(context)
                .Where(StayKpiRules.IsConfirmedStay())
                .Where(b => b.CheckInDate >= earliest)
                .Select(b => new { b.PropertyId, b.CheckInDate })
                .ToListAsync(ct))
            .GroupBy(b => b.PropertyId)
            .ToDictionary(g => g.Key, g => g.Select(b => b.CheckInDate).Order().ToList());
        var houses = await db.Properties
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .AsNoTracking()
            .Where(p => p.OrgId == orgId && ids.Contains(p.Id))
            .Select(p => new { p.Id, p.CheckInFrom, p.Timezone })
            .ToDictionaryAsync(p => p.Id, ct);

        return cleanings
            .Where(c => departures.ContainsKey(c.BookingId))
            .Select(c =>
            {
                var departure = departures[c.BookingId];
                var house = houses[c.PropertyId];
                DateTime? next = arrivals.GetValueOrDefault(c.PropertyId)?.Where(day => day.Date >= departure.Date).Cast<DateTime?>().FirstOrDefault();
                return new ReportCleaningTurn(c.At, next is { } day ? ArrivalInstant(day, house.CheckInFrom, house.Timezone) : null);
            })
            .ToList();
    }

    private static DateTime ArrivalInstant(DateTime day, TimeOnly? checkInFrom, string? timezone)
    {
        var local = DateOnly.FromDateTime(day).ToDateTime(checkInFrom ?? BookingFlowRules.FallbackCheckInTime, DateTimeKind.Unspecified);
        var zone = timezone is { Length: > 0 } && TimezoneHelper.IsValidTimezone(timezone) ? timezone : RomeCalendar.TimeZoneId;
        return TimezoneHelper.ConvertLocalToUtc(local, zone);
    }

    private async Task<IReadOnlyList<ReportSupplierJob>> JobsAsync(ReportSuiteContext context, DateTime from, DateTime until, CancellationToken ct)
    {
        var rows = await RequestsOf(context)
            .Where(r => (r.CompletedAt ?? r.CreatedAt) >= from && (r.CompletedAt ?? r.CreatedAt) < until)
            .Select(r => new
            {
                r.SupplierOrgId,
                Name = r.SupplierOrg.DisplayName != "" ? r.SupplierOrg.DisplayName : r.SupplierOrg.Name,
                r.CreatedAt,
                r.TakenAt,
                r.AutoAccepted,
                CompletedAt = DoneStatuses.Contains(r.Status) ? r.CompletedAt : null,
                r.ScheduledEndUtc,
                Cents = r.FinalAmountCents ?? r.QuotedAmountCents,
                r.Currency,
                Disputed = db.ServicePaymentDisputes.Any(d => d.ServiceRequestId == r.Id),
            })
            .ToListAsync(ct);
        return rows.Select(r => new ReportSupplierJob(
            r.SupplierOrgId, r.Name, r.CreatedAt, r.TakenAt, r.AutoAccepted, r.CompletedAt, r.ScheduledEndUtc,
            r.Cents is { } cents ? cents / 100m : null, r.Currency, r.Disputed)).ToList();
    }

    private async Task<IReadOnlyList<ReportFiling>> FilingsAsync(ReportSuiteContext context, ReportPeriod days, CancellationToken ct)
    {
        var ids = context.PropertyIds.ToHashSet();
        var report = await compliance.GetCoverageReportAsync(context.Scope, new ComplianceReportQuery(days.From, days.To), ct);
        return report.Rows
            .Where(r => ids.Contains(r.PropertyId))
            .Select(r => new ReportFiling(
                KindOf(r.Kind),
                r.Period,
                // What somebody else sends, with no proof in CasaZen, is neither on time nor late here.
                r.EvidenceClass is ComplianceEvidenceClass.OfficialProof or ComplianceEvidenceClass.Missing,
                r.EvidenceClass == ComplianceEvidenceClass.OfficialProof ? r.ProofAt : null,
                r.DeadlineAt))
            .ToList();
    }

    private static ReportFilingKind KindOf(ComplianceItemKind kind) => kind switch
    {
        ComplianceItemKind.Istat => ReportFilingKind.Istat,
        ComplianceItemKind.TouristTax => ReportFilingKind.TouristTax,
        _ => ReportFilingKind.Alloggiati,
    };

    private async Task<IReadOnlyList<ReportDoneAction>> DoneAsync(ReportSuiteContext context, DateTime from, DateTime until, CancellationToken ct)
    {
        var orgId = context.Scope.OrgId;
        var ids = context.PropertyIds;
        var channelMessages = await (
            from message in db.OtaMessages.AsNoTracking()
            join thread in db.OtaMessageThreads on message.ThreadId equals thread.Id
            where message.OrgId == orgId && thread.PropertyId != null && ids.Contains(thread.PropertyId.Value)
                && message.Direction == OtaMessageDirection.Outbound && message.DeliveryState != OtaMessageDeliveryState.Error
                && message.SentAt >= @from && message.SentAt < until
            select new { At = message.SentAt, Auto = message.Origin == MessageOrigin.Automation || message.Origin == MessageOrigin.Assistant }).ToListAsync(ct);
        var portalMessages = await db.GuestMessages.AsNoTracking()
            .Where(m => m.OrgId == orgId && ids.Contains(m.Thread.PropertyId) && m.Sender == GuestMessageSender.Host && m.CreatedAt >= from && m.CreatedAt < until)
            .Select(m => new { At = m.CreatedAt, Auto = m.Origin == MessageOrigin.Automation || m.Origin == MessageOrigin.Assistant })
            .ToListAsync(ct);
        var activities = await db.InternalActivities.AsNoTracking()
            .Where(a => a.OrgId == orgId && a.PropertyId != null && ids.Contains(a.PropertyId.Value) && a.Status == InternalActivity.StatusCompleted
                && a.CompletedAt >= from && a.CompletedAt < until)
            .Select(a => new { At = a.CompletedAt!.Value, Auto = a.ClosedBy == InternalActivity.ClosedBySystem })
            .ToListAsync(ct);
        var filings = await db.ComplianceSendLogEntries.AsNoTracking()
            .Where(s => s.OrgId == orgId && ids.Contains(s.PropertyId) && s.Sender != ComplianceSender.ChannelManager && s.SentAt >= from && s.SentAt < until)
            .Select(s => new { At = s.SentAt, Auto = s.Sender == ComplianceSender.CasaZen })
            .ToListAsync(ct);
        return channelMessages.Concat(portalMessages).Concat(activities).Concat(filings)
            .Select(a => new ReportDoneAction(RomeCalendar.DateInRome(a.At), a.Auto))
            .ToList();
    }
}
