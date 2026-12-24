using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class OwnerAccountingService : IOwnerReportLedger
{
    // A stay may be paid long before it is slept in, and its lines are posted on the payment when the org counts by cash.
    private const int ReportPrepaidMonths = 12;

    private static readonly OwnerLedgerSourceType[] StaySources = [OwnerLedgerSourceType.Booking, OwnerLedgerSourceType.MandateFlatFee];

    public async Task<ReportOwnerLedger> ReadAsync(
        Guid orgId, IReadOnlyCollection<Guid> propertyIds, ReportPeriod period, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(propertyIds);
        ArgumentNullException.ThrowIfNull(period);

        var ids = propertyIds.Distinct().ToList();
        var ownerships = ids.Count == 0
            ? []
            : await db.PropertyOwnerships.AsNoTracking()
                .Where(o => o.OrgId == orgId && ids.Contains(o.PropertyId))
                .ToListAsync(ct);
        if (ownerships.Count == 0)
            return new ReportOwnerLedger([], null);

        var periodStart = period.From.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var periodEnd = period.To.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var lastDeparture = await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId && ids.Contains(b.PropertyId))
            .Where(StayKpiRules.IsConfirmedStay())
            .Where(b => b.CheckInDate < periodEnd && b.CheckOutDate > periodStart)
            .MaxAsync(b => (DateTime?)b.CheckOutDate, ct);
        var lastDay = lastDeparture is { } departure && DateOnly.FromDateTime(departure) > period.To ? DateOnly.FromDateTime(departure) : period.To;
        var months = ReportMath.MonthsOf(new ReportPeriod(period.From, lastDay)).Select(Period.Of).ToList();

        var firstMonth = Period.Of(new DateOnly(period.From.Year, period.From.Month, 1).AddMonths(-ReportPrepaidMonths));
        var final = await FinalOwnerMonthsAsync(orgId, firstMonth, months[^1], ct);

        var from = firstMonth.First;
        var until = months[^1].Last;
        var posted = await db.OwnerLedgerEntries.AsNoTracking()
            .Where(e => e.OrgId == orgId && e.PropertyId != null && ids.Contains(e.PropertyId.Value)
                && e.RecognitionDate >= from && e.RecognitionDate <= until)
            .ToListAsync(ct);
        var entries = posted
            .Where(e => final.Contains((e.PropertyOwnerId, new Period(e.PeriodYear, e.PeriodMonth))))
            .Select(e => (Entry: e, Forecast: false))
            .ToList();

        int closed = 0, counted = 0;
        var open = new List<DateOnly>();
        foreach (var month in months)
        {
            var owners = ownerships
                .Where(o => o.OwnershipStart < month.EndUtc && (o.OwnershipEnd == null || o.OwnershipEnd >= month.StartUtc))
                .Select(o => o.PropertyOwnerId)
                .ToHashSet();
            if (owners.Count == 0)
                continue;

            var isFinal = owners.All(owner => final.Contains((owner, month)));
            if (month.First <= period.To)
            {
                counted++;
                if (isFinal)
                    closed++;
                else
                    open.Add(month.First);
            }

            if (isFinal)
                continue;

            var plan = await PlanAsync(orgId, month, ct);
            entries.AddRange(plan.Entries
                .Where(e => e.PropertyId is { } id && ids.Contains(id) && !final.Contains((e.PropertyOwnerId, month)))
                .Select(e => (Entry: e, Forecast: true)));
        }

        var paymentIds = entries
            .Where(e => e.Entry.SourceType == OwnerLedgerSourceType.Payment && e.Entry.SourceId != null)
            .Select(e => e.Entry.SourceId!.Value)
            .Distinct()
            .ToList();
        var bookingOfPayment = paymentIds.Count == 0
            ? []
            : await db.Payments.AsNoTracking()
                .Where(p => p.OrgId == orgId && paymentIds.Contains(p.Id))
                .Select(p => new { p.Id, p.BookingId })
                .ToDictionaryAsync(p => p.Id, p => p.BookingId, ct);

        var lines = entries.Select(e => LineOf(e.Entry, e.Forecast, bookingOfPayment)).ToList();
        return new ReportOwnerLedger(lines, counted == 0 ? null : new ReportMarginMonths(closed, counted, open));
    }

    private async Task<HashSet<(Guid OwnerId, Period Month)>> FinalOwnerMonthsAsync(Guid orgId, Period first, Period last, CancellationToken ct)
    {
        var from = first.Year * 12 + first.Month;
        var until = last.Year * 12 + last.Month;
        var published = await db.OwnerStatementVersions.AsNoTracking()
            .Where(v => v.OrgId == orgId && v.PublishedAt != null && v.PeriodYear * 12 + v.PeriodMonth >= from && v.PeriodYear * 12 + v.PeriodMonth <= until)
            .Select(v => new { v.PropertyOwnerId, v.PeriodYear, v.PeriodMonth })
            .ToListAsync(ct);
        var closed = await db.OwnerClosePeriods.AsNoTracking()
            .Where(p => p.OrgId == orgId && p.Status == OwnerClosePeriodStatus.Closed
                && p.PeriodYear * 12 + p.PeriodMonth >= from && p.PeriodYear * 12 + p.PeriodMonth <= until)
            .Select(p => new { p.PropertyOwnerId, p.PeriodYear, p.PeriodMonth })
            .ToListAsync(ct);
        return published.Concat(closed).Select(p => (p.PropertyOwnerId, new Period(p.PeriodYear, p.PeriodMonth))).ToHashSet();
    }

    private static ReportOwnerLedgerLine LineOf(OwnerLedgerEntry entry, bool forecast, Dictionary<Guid, Guid> bookingOfPayment)
    {
        Guid? booking = entry.SourceId is not { } source ? null
            : StaySources.Contains(entry.SourceType) ? source
            : entry.SourceType == OwnerLedgerSourceType.Payment && bookingOfPayment.TryGetValue(source, out var paid) ? paid
            : null;
        return new ReportOwnerLedgerLine(
            entry.PropertyOwnerId, entry.PropertyId!.Value, entry.RecognitionDate, entry.EntryType, entry.SourceType, entry.Amount,
            StayCurrency.Normalize(entry.StatementCurrency), forecast, booking);
    }
}
