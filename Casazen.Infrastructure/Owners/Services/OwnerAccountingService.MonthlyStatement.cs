using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Owners.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class OwnerAccountingService : IOwnerMonthlyStatementService
{
    private sealed record TransferRow(
        Guid PayoutId, Guid OwnerId, DateOnly PaidOn, DateOnly? ExecutionDate, WireBatchStatus? BatchStatus, int StatementYear, int StatementMonth,
        string Currency, decimal Gross, decimal Withholding, decimal Net, string? Reference, int? SlipNumber);

    public async Task<OwnerMonthlyStatement> GetStatementAsync(
        Guid orgId,
        Guid ownerId,
        int year,
        int month,
        OwnerStatementAudience audience,
        OwnerStatementView? view = null,
        CancellationToken ct = default)
    {
        var period = Period.Of(year, month);
        await EnsureOwnerAsync(orgId, ownerId, ct);

        // The same split as the net of a stay: a month published or closed reads what was posted, an open one what the planner would post now.
        var final = await db.OwnerStatementVersions.AsNoTracking()
                        .AnyAsync(v => v.OrgId == orgId && v.PropertyOwnerId == ownerId && v.PeriodYear == year && v.PeriodMonth == month && v.PublishedAt != null, ct)
                    || await db.OwnerClosePeriods.AsNoTracking()
                        .AnyAsync(p => p.OrgId == orgId && p.PropertyOwnerId == ownerId && p.PeriodYear == year && p.PeriodMonth == month
                            && p.Status == OwnerClosePeriodStatus.Closed, ct);
        var posted = await db.OwnerLedgerEntries.AsNoTracking()
            .Where(e => e.OrgId == orgId && e.PropertyOwnerId == ownerId && e.PeriodYear == year && e.PeriodMonth == month)
            .ToListAsync(ct);
        List<OwnerLedgerEntry> entries;
        if (final)
        {
            entries = posted;
        }
        else
        {
            var plan = await PlanAsync(orgId, period, ct);
            entries = plan.Entries.Where(e => e.PropertyOwnerId == ownerId)
                .Concat(posted.Where(e => !IsPlanned(plan, e.SourceType)))
                .ToList();
        }

        var owned = await StatementPropertiesAsync(orgId, ownerId, period, entries, ct);
        var properties = view is null ? owned : owned.Where(p => view.PropertyIds.Contains(p.Id)).ToList();
        var ids = properties.Select(p => p.Id).ToList();
        var stayIds = view is null ? ids : ids.Where(view.StayPropertyIds.Contains).ToList();
        var bookingOfEntry = await BookingsOfEntriesAsync(orgId, entries, ct);

        var start = period.StartUtc;
        var end = period.EndUtc;
        var occupied = ids.Count == 0
            ? []
            : await NetBookingsAsync(orgId, b => ids.Contains(b.PropertyId) && b.CheckInDate < end && b.CheckOutDate > start, ct);
        var ownStays = await new OwnerPortalReach(orgId, ownerId, ids, stayIds).OwnStaysAsync(db, period.First, period.Last, ct);
        var days = period.Last.Day;
        var facts = properties
            .Select(p => new OwnerMonthlyPropertyFacts(
                p.Id, p.Name, p.ShortCode,
                occupied.Where(b => b.PropertyId == p.Id)
                    .Sum(b => OwnerBookingNetRules.NightsWithin(DateOnly.FromDateTime(b.CheckIn), DateOnly.FromDateTime(b.CheckOut), period.First, period.Last)),
                ownStays.Where(s => s.PropertyId == p.Id).Sum(s => s.NightsInPeriod),
                days))
            .ToList();

        var transfers = (await TransferRowsAsync(orgId, ownerId, ct))
            .Where(t => t.StatementYear == year && t.StatementMonth == month)
            .Select(t => new OwnerMonthlyTransfer(
                t.PayoutId, t.PaidOn, t.ExecutionDate, OwnerMonthlyStatementRules.TransferStateOf(t.BatchStatus), t.Currency, t.Gross, t.Withholding, t.Net,
                t.Reference))
            .ToList();

        var names = await OwnerNamesAsync(orgId, [ownerId], ct);
        return OwnerMonthlyStatementRules.Build(new OwnerMonthlyStatementInput(
            ownerId,
            names.GetValueOrDefault(ownerId) ?? string.Empty,
            year,
            month,
            final ? OwnerNetStatus.Final : OwnerNetStatus.Estimate,
            audience,
            entries,
            bookingOfEntry,
            facts,
            ownStays,
            transfers,
            OwnerLevelVisible: properties.Count == owned.Count));
    }

    public async Task<OwnerPayoutSchedule> GetPayoutScheduleAsync(Guid orgId, DateOnly? from, DateOnly? to, Guid? ownerId, CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var thisMonth = new DateOnly(today.Year, today.Month, 1);
        var start = from ?? thisMonth.AddMonths(-3);
        var finish = to ?? thisMonth.AddMonths(2).AddDays(-1);
        if (finish < start || finish.DayNumber - start.DayNumber + 1 > OwnerMonthlyStatementRules.MaxScheduleDays)
            throw new DomainRuleException(OwnerMonthlyStatementRules.ScheduleInvalid, OwnerMonthlyStatementRules.ScheduleInvalidMessageKey, OwnerMonthlyStatementRules.MaxScheduleDays);
        if (ownerId is { } owner)
            await EnsureOwnerAsync(orgId, owner, ct);

        var rows = (await TransferRowsAsync(orgId, ownerId, ct))
            .Select(t => (Row: t, Date: t.ExecutionDate ?? t.PaidOn))
            .Where(t => t.Date >= start && t.Date <= finish)
            .ToList();
        var names = await OwnerNamesAsync(orgId, rows.Select(r => r.Row.OwnerId).Distinct().ToList(), ct);
        var schedule = rows
            .Select(r =>
            {
                var state = OwnerMonthlyStatementRules.TransferStateOf(r.Row.BatchStatus);
                return new OwnerPayoutScheduleRow(
                    r.Row.PayoutId, r.Row.OwnerId, names.GetValueOrDefault(r.Row.OwnerId) ?? string.Empty, r.Date, r.Row.PaidOn, r.Row.ExecutionDate, state,
                    state != OwnerTransferState.Paid && r.Date > today, r.Row.StatementYear, r.Row.StatementMonth, r.Row.Currency, r.Row.Gross,
                    r.Row.Withholding, r.Row.Net, r.Row.Reference, r.Row.SlipNumber);
            })
            .OrderBy(r => r.Date)
            .ThenBy(r => r.OwnerName, StringComparer.CurrentCulture)
            .ThenBy(r => r.PayoutId)
            .ToList();
        var totals = schedule
            .GroupBy(r => r.Currency, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new OwnerPayoutScheduleTotals(
                g.Key, g.Where(r => r.Upcoming).Sum(r => r.Net), g.Where(r => !r.Upcoming).Sum(r => r.Net), g.Count(r => r.Upcoming), g.Count(r => !r.Upcoming)))
            .ToList();
        return new OwnerPayoutSchedule(start, finish, today, schedule, totals);
    }

    public async Task<IReadOnlyList<OwnerPropertyBalance>> GetPropertyBalancesAsync(Guid orgId, Guid? ownerId, CancellationToken ct = default)
    {
        if (ownerId is { } owner)
            await EnsureOwnerAsync(orgId, owner, ct);

        var sums = await db.OwnerLedgerEntries.AsNoTracking()
            .CountingInBalance()
            .Where(e => e.OrgId == orgId && (ownerId == null || e.PropertyOwnerId == ownerId))
            .GroupBy(e => new { e.PropertyOwnerId, e.PropertyId, e.StatementCurrency })
            .Select(g => new { g.Key.PropertyOwnerId, g.Key.PropertyId, g.Key.StatementCurrency, Balance = g.Sum(e => e.Amount) })
            .ToListAsync(ct);
        sums = sums.Where(s => s.Balance != 0m).ToList();

        var names = await OwnerNamesAsync(orgId, sums.Select(s => s.PropertyOwnerId).Distinct().ToList(), ct);
        var propertyIds = sums.Where(s => s.PropertyId != null).Select(s => s.PropertyId!.Value).Distinct().ToList();
        var properties = await db.Properties
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .AsNoTracking()
            .Where(p => p.OrgId == orgId && propertyIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        return sums
            .Select(s => new OwnerPropertyBalance(
                s.PropertyOwnerId, names.GetValueOrDefault(s.PropertyOwnerId) ?? string.Empty, s.PropertyId,
                s.PropertyId is { } id ? properties.GetValueOrDefault(id) : null, s.StatementCurrency, s.Balance))
            .OrderBy(b => b.OwnerName, StringComparer.CurrentCulture)
            .ThenBy(b => b.OwnerId)
            .ThenBy(b => b.PropertyName is null)
            .ThenBy(b => b.PropertyName, StringComparer.CurrentCulture)
            .ThenBy(b => b.Currency, StringComparer.Ordinal)
            .ToList();
    }

    private sealed record StatementPropertyRow(Guid Id, string Name, string? ShortCode);

    private async Task<List<StatementPropertyRow>> StatementPropertiesAsync(
        Guid orgId, Guid ownerId, Period period, IReadOnlyList<OwnerLedgerEntry> entries, CancellationToken ct)
    {
        var start = period.StartUtc;
        var end = period.EndUtc;
        var owned = await db.PropertyOwnerships.AsNoTracking()
            .Where(o => o.OrgId == orgId && o.PropertyOwnerId == ownerId && o.OwnershipStart < end && (o.OwnershipEnd == null || o.OwnershipEnd >= start))
            .Select(o => o.PropertyId)
            .ToListAsync(ct);
        var ids = owned
            .Concat(entries.Where(e => e.PropertyId != null).Select(e => e.PropertyId!.Value))
            .Distinct()
            .ToList();
        return await db.Properties
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .AsNoTracking()
            .Where(p => p.OrgId == orgId && ids.Contains(p.Id))
            .Select(p => new StatementPropertyRow(p.Id, p.Name, p.ShortCode))
            .ToListAsync(ct);
    }

    // The sources a stay's lines come from, as the net of a stay reads them: the booking, its payments, its flat fees, its cleanings and the costs entered on it.
    private async Task<Dictionary<Guid, OwnerMonthlyBookingFacts>> BookingsOfEntriesAsync(Guid orgId, IReadOnlyList<OwnerLedgerEntry> entries, CancellationToken ct)
    {
        List<Guid> SourcesOf(OwnerLedgerSourceType type) =>
            entries.Where(e => e.SourceType == type && e.SourceId != null).Select(e => e.SourceId!.Value).Distinct().ToList();

        var paymentIds = SourcesOf(OwnerLedgerSourceType.Payment);
        var cleaningIds = SourcesOf(OwnerLedgerSourceType.CleaningRequest);
        var chargeIds = SourcesOf(OwnerLedgerSourceType.OwnerCharge);
        var bookingOf = new Dictionary<(OwnerLedgerSourceType, Guid), Guid>();
        foreach (var id in SourcesOf(OwnerLedgerSourceType.Booking))
            bookingOf[(OwnerLedgerSourceType.Booking, id)] = id;
        foreach (var id in SourcesOf(OwnerLedgerSourceType.MandateFlatFee))
            bookingOf[(OwnerLedgerSourceType.MandateFlatFee, id)] = id;
        foreach (var p in await db.Payments.AsNoTracking().Where(p => p.OrgId == orgId && paymentIds.Contains(p.Id)).Select(p => new { p.Id, p.BookingId }).ToListAsync(ct))
            bookingOf[(OwnerLedgerSourceType.Payment, p.Id)] = p.BookingId;
        foreach (var r in await db.ServiceRequests.AsNoTracking()
                     .Where(r => r.OrgId == orgId && cleaningIds.Contains(r.Id) && r.BookingId != null)
                     .Select(r => new { r.Id, BookingId = r.BookingId!.Value })
                     .ToListAsync(ct))
            bookingOf[(OwnerLedgerSourceType.CleaningRequest, r.Id)] = r.BookingId;
        foreach (var c in await db.OwnerCharges.AsNoTracking()
                     .Where(c => c.OrgId == orgId && chargeIds.Contains(c.Id) && c.BookingId != null)
                     .Select(c => new { c.Id, BookingId = c.BookingId!.Value })
                     .ToListAsync(ct))
            bookingOf[(OwnerLedgerSourceType.OwnerCharge, c.Id)] = c.BookingId;

        var bookingIds = bookingOf.Values.Distinct().ToList();
        var bookings = (await db.Bookings.AsNoTracking()
                .Where(b => b.OrgId == orgId && bookingIds.Contains(b.Id))
                .Select(b => new { b.Id, b.PropertyId, b.BookingCode, b.CheckInDate, b.CheckOutDate, b.Source })
                .ToListAsync(ct))
            .ToDictionary(
                b => b.Id,
                b => new OwnerMonthlyBookingFacts(
                    b.Id, b.PropertyId, BookingCodes.Format(b.BookingCode), DateOnly.FromDateTime(b.CheckInDate), DateOnly.FromDateTime(b.CheckOutDate),
                    ChannelOf(b.Source)));

        var result = new Dictionary<Guid, OwnerMonthlyBookingFacts>();
        foreach (var entry in entries)
        {
            if (entry.SourceId is { } source && bookingOf.TryGetValue((entry.SourceType, source), out var bookingId)
                && bookings.TryGetValue(bookingId, out var booking))
            {
                result[entry.Id] = booking;
            }
        }

        return result;
    }

    // A reversed payout is not a transfer: only the confirmed ones, with the state of the bank file that carries them, if any.
    private async Task<List<TransferRow>> TransferRowsAsync(Guid orgId, Guid? ownerId, CancellationToken ct) =>
        await (from p in db.OwnerPayouts.AsNoTracking()
               join v in db.OwnerStatementVersions.AsNoTracking() on p.OwnerStatementVersionId equals v.Id
               where p.OrgId == orgId && v.OrgId == orgId && p.Status == OwnerPayoutStatus.Confirmed && (ownerId == null || p.PropertyOwnerId == ownerId)
               let batch = (from link in db.WireBatchPayouts
                            join b in db.WireBatches on link.WireBatchId equals b.Id
                            where link.OrgId == orgId && link.OwnerPayoutId == p.Id
                            select new { b.Status, b.ExecutionDate }).FirstOrDefault()
               select new TransferRow(
                   p.Id, p.PropertyOwnerId, p.PaidOn, batch == null ? null : batch.ExecutionDate, batch == null ? null : (WireBatchStatus?)batch.Status,
                   v.PeriodYear, v.PeriodMonth, p.Currency, p.GrossAmount, p.WithholdingAmount, p.NetAmount, p.Reference, p.SlipNumber))
            .ToListAsync(ct);

    private async Task<Dictionary<Guid, string>> OwnerNamesAsync(Guid orgId, IReadOnlyCollection<Guid> ownerIds, CancellationToken ct)
    {
        var ids = ownerIds.ToList();
        return await db.PropertyOwners.AsNoTracking().Where(o => o.OrgId == orgId && ids.Contains(o.Id))
            .Select(o => new { o.Id, o.LegalName, o.FirstName, o.LastName })
            .ToDictionaryAsync(o => o.Id, o => string.IsNullOrWhiteSpace(o.LegalName) ? $"{o.FirstName} {o.LastName}".Trim() : o.LegalName, ct);
    }
}
