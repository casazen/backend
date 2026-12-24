using Casazen.Core.Authorization;
using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class ReportSuiteReader(AppDbContext db, IConfiguration configuration, TimeProvider? timeProvider = null) : IReportSuiteReader
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<ReportSuiteContext> OpenAsync(HostScope scope, ReportSuiteQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);

        if (HostReportRules.CheckPeriod(query.From, query.To) != HostReportPeriodCheck.Ok)
            throw new ArgumentException("The days are not in order, too many or out of the supported years.", nameof(query));

        // A deleted property still has its stays and its money, so it stays in a report of every property; nobody can ask for it by name.
        var rows = await db.Properties
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .AsNoTracking()
            .Where(p => p.OrgId == scope.OrgId)
            .InScope(scope)
            .Select(p => new { p.Id, p.Name, p.Currency, p.IsActive, p.IsDeleted, p.RentalMode, p.CreatedAt, p.MinNights, p.City, p.Country })
            .ToListAsync(cancellationToken);

        var orgId = scope.OrgId;
        var firstStays = await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId)
            .InScope(scope)
            .Where(StayKpiRules.IsConfirmedStay())
            .GroupBy(b => b.PropertyId)
            .Select(g => new { PropertyId = g.Key, CheckIn = g.Min(b => b.CheckInDate) })
            .ToDictionaryAsync(g => g.PropertyId, g => g.CheckIn, cancellationToken);
        DateTime SinceOf(Guid propertyId, DateTime createdAt)
        {
            var added = RomeCalendar.DateInRome(createdAt).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            return firstStays.TryGetValue(propertyId, out var checkIn) && checkIn.Date < added ? checkIn.Date : added;
        }

        var asked = query.PropertyIds.Distinct().ToList();
        var reachable = rows.Where(p => !p.IsDeleted).Select(p => p.Id).ToHashSet();
        if (asked.FirstOrDefault(id => !reachable.Contains(id)) is var missing && missing != Guid.Empty)
            throw new NotFoundException($"Property {missing} not found") { MessageKey = "PropertyNotFound" };

        var all = rows
            .Select(p => new ReportSuiteProperty(
                p.Id, p.Name, StayCurrency.Normalize(p.Currency), p.IsActive && !p.IsDeleted && p.RentalMode == RentalMode.Short,
                p.CreatedAt, p.MinNights, p.City, p.Country, SinceOf(p.Id, p.CreatedAt)))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Id)
            .ToList();
        var wanted = asked.Count == 0 ? all : all.Where(p => asked.Contains(p.Id)).ToList();
        var listed = wanted.Where(p => p.Listed).ToList();
        var choice = ReportCurrencyRules.Choose((listed.Count > 0 ? listed : wanted).Select(p => p.Currency), query.Currency);

        return new ReportSuiteContext(
            scope,
            query,
            HostReportRules.PeriodOf(query.From, query.To),
            ReportSuitePeriods.ComparisonOf(query.From, query.To, query.Compare),
            RomeCalendar.TodayAt(_clock.GetUtcNow()),
            choice.Currency,
            ReportCurrencyRules.Choose(all.Where(p => p.Listed).Select(p => p.Currency), null).Currencies,
            wanted.Where(p => p.Currency == choice.Currency).ToList(),
            listed.Where(p => p.Currency != choice.Currency).ToList(),
            all.Where(p => p.Listed).ToList());
    }

    public Task<IReadOnlyList<ReportStay>> StaysAsync(
        ReportSuiteContext context, HostDashboardPeriod period, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return db.ReportBookings(context).ConfirmedIn(period).ToReportStaysAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ReportPropertyNights>> NightsAsync(
        ReportSuiteContext context, HostDashboardPeriod period, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(period);

        var ids = context.ListedIds;
        if (ids.Count == 0)
            return [];

        var cutoff = CheckoutHolds.CutoffAt(_clock.GetUtcNow().UtcDateTime, CheckoutHolds.GetTtlMinutes(configuration));
        var stays = await db.ReportBookings(context)
            .Where(b => ids.Contains(b.PropertyId))
            .Where(PropertyOccupancy.BookingTakesNightIn(period.From, period.To))
            .Where(CheckoutHolds.OccupiesDates(cutoff))
            .Select(b => new { b.PropertyId, Pending = b.Status == BookingStatus.Pending, Start = b.CheckInDate, End = b.CheckOutDate })
            .ToListAsync(cancellationToken);

        var orgId = context.Scope.OrgId;
        var blocks = await db.CalendarBlocks.AsNoTracking()
            .Where(b => b.OrgId == orgId && ids.Contains(b.PropertyId))
            .Where(PropertyOccupancy.BlockTakesNightIn(period.From, period.To))
            .Select(b => new { b.PropertyId, Manual = b.Source == CalendarBlockSource.Manual, Start = b.StartUtc, End = b.EndUtc })
            .ToListAsync(cancellationToken);

        var (firstDay, endDay) = (DateOnly.FromDateTime(period.From), DateOnly.FromDateTime(period.To));
        var offSale = await db.PropertyDayRules.AsNoTracking()
            .Where(r => r.OrgId == orgId && ids.Contains(r.PropertyId) && r.ClosedToSale && r.StayDate >= firstDay && r.StayDate < endDay)
            .Select(r => new { r.PropertyId, r.StayDate })
            .ToListAsync(cancellationToken);

        var staysOf = stays.ToLookup(s => s.PropertyId);
        var blocksOf = blocks.ToLookup(b => b.PropertyId);
        var offSaleOf = offSale.ToLookup(r => r.PropertyId, r => r.StayDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));

        var sinceOf = context.Properties.ToDictionary(p => p.Id, p => p.Since);
        return ids.Select(id =>
        {
            HashSet<DateTime> sold = [], held = [], closed = [.. offSaleOf[id]];
            foreach (var stay in staysOf[id])
                (stay.Pending ? held : sold).UnionWith(PropertyOccupancy.NightsIn(stay.Start, stay.End, period.From, period.To));
            foreach (var block in blocksOf[id])
                (block.Manual ? closed : sold).UnionWith(PropertyOccupancy.NightsIn(block.Start, block.End, period.From, period.To));
            held.ExceptWith(sold);
            closed.ExceptWith(sold);
            closed.ExceptWith(held);
            return new ReportPropertyNights(id, sold, held, closed, sinceOf[id]);
        }).ToList();
    }
}
