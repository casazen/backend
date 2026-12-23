using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Multitenancy;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Owners.Services;

// The figures of the owner overview. Every amount comes from the net of the stays (IOwnerBookingNetService, the planner of the monthly statement) and from
// the published statements; nothing is computed twice. No guest data is read.
public sealed class OwnerPortalSummaryService(IServiceScopeFactory scopes, IOwnerPortalService portal, TimeProvider clock) : IOwnerPortalSummaryService
{
    private sealed record PropertyRow(Guid Id, Guid OrgId, string Name, string? ShortCode, string City, string Currency);

    public async Task<OwnerPortalSummary> GetAsync(OwnerPortalAccess access, int? year, int? month, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        access.Require(OwnerPortalPermission.AccountingRead);
        var monthStart = MonthOf(year, month);
        var monthEnd = monthStart.AddMonths(1).AddDays(-1);
        var yearStart = new DateOnly(monthStart.Year, 1, 1);
        var yearEnd = new DateOnly(monthStart.Year, 12, 31);
        var previousStart = monthStart.AddMonths(-1);
        // The day before is read too, so the stays that leave on the first day of the year (or of the previous month) are in.
        var from = (previousStart < yearStart ? previousStart : yearStart).AddDays(-1);

        var rows = new List<OwnerPortalBookingRow>();
        var stays = new List<OwnerPortalOwnStay>();
        var properties = new List<PropertyRow>();
        // An agency may show the statements and not the bookings: its houses stay in the overview, with no figure taken from a stay.
        var visible = access.ForBookings().With(OwnerPortalPermission.AccountingRead).Select(g => (g.OrgId, g.PropertyOwnerId)).ToHashSet();
        foreach (var reach in OwnerPortalReach.Of(access, null))
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(reach.OrgId);
            var net = scope.ServiceProvider.GetRequiredService<IOwnerBookingNetService>();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (visible.Contains((reach.OrgId, reach.OwnerId)))
                rows.AddRange(await net.ListForOwnerAsync(reach.OrgId, reach.OwnerId, reach.PropertyIds, from, yearEnd, OwnerPortalCountBy.Nights, ct));
            stays.AddRange(await reach.OwnStaysAsync(db, from, yearEnd, ct));
            var ids = reach.PropertyIds.ToList();
            properties.AddRange(await db.Properties.AsNoTracking()
                .Where(p => p.OrgId == reach.OrgId && ids.Contains(p.Id))
                .Select(p => new PropertyRow(p.Id, p.OrgId, p.Name, p.ShortCode, p.City, p.Currency))
                .ToListAsync(ct));
        }

        rows = rows.DistinctBy(r => (r.PropertyId, r.BookingRef)).ToList();
        stays = stays.DistinctBy(s => s.StayId).ToList();
        properties = properties.DistinctBy(p => p.Id).OrderBy(p => p.Name, StringComparer.CurrentCulture).ThenBy(p => p.Id).ToList();
        var days = monthEnd.Day;

        var nights = new OwnerPortalNights(
            rows.Sum(r => Within(r.Arrival, r.Departure, monthStart, monthEnd)),
            stays.Sum(s => Within(s.Arrival, s.Departure, monthStart, monthEnd)),
            days * properties.Count,
            Rate(rows.Sum(r => Within(r.Arrival, r.Departure, monthStart, monthEnd)), days * properties.Count),
            rows.Sum(r => Within(r.Arrival, r.Departure, yearStart, yearEnd)),
            stays.Sum(s => Within(s.Arrival, s.Departure, yearStart, yearEnd)));

        var propertySummaries = properties.Select(p =>
        {
            var own = rows.Where(r => r.PropertyId == p.Id).ToList();
            var booked = own.Sum(r => Within(r.Arrival, r.Departure, monthStart, monthEnd));
            var leaving = own.Where(r => r.Departure >= monthStart && r.Departure <= monthEnd).ToList();
            return new OwnerPortalPropertySummary(
                p.Id,
                p.OrgId,
                p.Name,
                string.IsNullOrWhiteSpace(p.ShortCode) ? null : p.ShortCode,
                string.IsNullOrWhiteSpace(p.City) ? null : p.City,
                leaving.FirstOrDefault()?.Currency ?? own.FirstOrDefault()?.Currency ?? p.Currency,
                booked,
                stays.Where(s => s.PropertyId == p.Id).Sum(s => Within(s.Arrival, s.Departure, monthStart, monthEnd)),
                Rate(booked, days),
                leaving.Sum(r => r.Net),
                leaving.Count > 0 && leaving.All(r => r.Status == OwnerNetStatus.Final));
        }).ToList();

        var showsStatements = access.ForStatements().With(OwnerPortalPermission.AccountingRead).Count > 0;
        var statements = (showsStatements ? await portal.GetOwnerStatementsAsync(access.OwnerUserId, ct) : [])
            .Where(s => !s.Superseded)
            .OrderByDescending(s => s.Year)
            .ThenByDescending(s => s.Month)
            .ThenByDescending(s => s.PublishedAt)
            .ToList();
        var yearRows = rows.Where(r => r.Departure >= yearStart && r.Departure <= yearEnd).ToList();
        var currencies = yearRows.Select(r => r.Currency)
            .Concat(rows.Where(r => r.Departure >= previousStart && r.Departure <= monthEnd).Select(r => r.Currency))
            .Concat(statements.Select(s => s.Currency))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(currency => new OwnerPortalCurrencySummary(
                currency,
                yearRows.Where(r => r.Currency == currency).Sum(r => r.Net),
                yearRows.Where(r => r.Currency == currency && r.Status == OwnerNetStatus.Estimate).Sum(r => r.Net),
                LastOf(statements.FirstOrDefault(s => s.Currency == currency)),
                NextPayoutOf(rows, currency, previousStart, monthStart)))
            .ToList();

        return new OwnerPortalSummary(monthStart.Year, monthStart.Month, currencies, nights, propertySummaries);
    }

    private DateOnly MonthOf(int? year, int? month)
    {
        if (year is null && month is null)
        {
            var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            return new DateOnly(today.Year, today.Month, 1);
        }

        if (year is not (>= 2000 and <= 2100) || month is not (>= 1 and <= 12))
            throw new DomainRuleException(OwnerPortalSummaryErrors.MonthInvalid, OwnerPortalSummaryErrors.MonthInvalidMessageKey);
        return new DateOnly(year.Value, month.Value, 1);
    }

    private static int Within(DateOnly arrival, DateOnly departure, DateOnly from, DateOnly to) =>
        OwnerBookingNetRules.NightsWithin(arrival, departure, from, to);

    private static decimal Rate(int nights, int available) => available <= 0 ? 0m : Math.Round((decimal)nights / available, 4);

    // The net of the statement is before the withholding; what reached the owner is the sum of the transfers of its payout slips.
    private static OwnerPortalLastStatement? LastOf(OwnerPortalStatementInfo? statement) =>
        statement is null
            ? null
            : new OwnerPortalLastStatement(
                statement.StatementId,
                statement.AgencyId,
                statement.AgencyName,
                statement.Year,
                statement.Month,
                statement.Totals.Period - statement.Totals.Withholding,
                statement.PayoutSlips.Count > 0,
                statement.PayoutSlips.Count > 0 ? statement.PayoutSlips.Max(p => p.PaidOn) : null,
                statement.PayoutSlips.Count > 0 ? statement.PayoutSlips.Sum(p => p.NetAmount) : null);

    // The next transfer settles the oldest month, of the previous and the current one, whose net is still an estimate.
    private static OwnerPortalNextPayout? NextPayoutOf(IReadOnlyList<OwnerPortalBookingRow> rows, string currency, params DateOnly[] months)
    {
        foreach (var start in months)
        {
            var end = start.AddMonths(1).AddDays(-1);
            var estimate = rows.Where(r => r.Currency == currency && r.Status == OwnerNetStatus.Estimate && r.Departure >= start && r.Departure <= end).ToList();
            if (estimate.Count > 0)
                return new OwnerPortalNextPayout(start.Year, start.Month, estimate.Sum(r => r.Net));
        }

        return null;
    }
}
