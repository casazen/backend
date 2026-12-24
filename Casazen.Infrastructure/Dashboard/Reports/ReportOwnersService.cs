using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class ReportOwnersService(
    AppDbContext db, IReportSuiteReader reader, IOwnerReportLedger ledger, IOwnerMonthlyStatementService statements) : IReportOwnersService
{
    private sealed record PeriodFacts(
        IReadOnlyList<ReportOwnerLedgerLine> Lines,
        ReportMarginMonths? Months,
        IReadOnlyList<ReportOwnerUse> OwnUse,
        IReadOnlyDictionary<Guid, decimal?> Rates);

    public async Task<ReportOwnersView> GetAsync(ReportSuiteContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var orgId = context.Scope.OrgId;
        var ids = context.PropertyIds;
        var days = ReportPeriod.Of(context.Period);
        var facts = await FactsAsync(context, context.Period, ct);
        var before = context.Comparison is { } comparison ? await FactsAsync(context, comparison, ct) : null;

        // Everyone who holds one of the houses today or was paid for them in these days: a report for some houses never names the other owners.
        var now = context.Today;
        var holders = await db.PropertyOwnerships.AsNoTracking()
            .Where(o => o.OrgId == orgId && ids.Contains(o.PropertyId) && o.OwnershipStart <= now && (o.OwnershipEnd == null || o.OwnershipEnd >= now))
            .Select(o => o.PropertyOwnerId)
            .Distinct()
            .ToListAsync(ct);
        var ownerIds = holders.Union(facts.Lines.Select(l => l.OwnerId)).ToList();
        var owners = (await db.PropertyOwners.AsNoTracking()
                .Where(o => o.OrgId == orgId && ownerIds.Contains(o.Id))
                .Select(o => new { o.Id, o.FirstName, o.LastName, Anonymized = o.AnonymizedAt != null })
                .ToListAsync(ct))
            .ToDictionary(o => o.Id, o => (Name: o.Anonymized ? null : (string?)$"{o.FirstName} {o.LastName}".Trim(), o.Anonymized));

        var (toTransfer, toTransferCount) = await ToTransferAsync(context, owners.Keys, ct);
        return new ReportOwnersView(
            ReportOwnerRules.FiguresOf(facts.Lines, context.Currency, facts.OwnUse, facts.Rates),
            before is null ? null : ReportOwnerRules.FiguresOf(before.Lines, context.Currency, before.OwnUse, before.Rates),
            toTransfer,
            toTransferCount,
            await StatementsAsync(orgId, facts.Lines, days, DateOnly.FromDateTime(context.Today), ct),
            facts.Months,
            await ExpiringAsync(orgId, holders, owners, DateOnly.FromDateTime(context.Today), ct),
            ReportOwnerRules.RowsOf(facts.Lines, before?.Lines, context.Currency, days, owners));
    }

    private async Task<PeriodFacts> FactsAsync(ReportSuiteContext context, HostDashboardPeriod period, CancellationToken ct)
    {
        var orgId = context.Scope.OrgId;
        var ids = context.PropertyIds;
        var days = ReportPeriod.Of(period);
        var stays = await reader.StaysAsync(context, period, ct);
        var read = await ledger.ReadAsync(orgId, ids, days, ct);
        var nights = stays.ToDictionary(s => s.Id, s => new ReportStayNights(DateOnly.FromDateTime(s.CheckIn), DateOnly.FromDateTime(s.CheckOut)));

        var own = await db.OwnerStayRequests.AsNoTracking()
            .Where(s => s.OrgId == orgId && ids.Contains(s.PropertyId) && s.Status == OwnerStayStatus.Approved
                && s.StartDate <= days.To && s.EndDate > days.From)
            .Select(s => new { s.PropertyId, s.StartDate, s.EndDate })
            .ToListAsync(ct);
        var rates = stays.GroupBy(s => s.PropertyId)
            .ToDictionary(g => g.Key, g => StayNights.FiguresOf(g, [], period.From, period.To).Adr);
        return new PeriodFacts(
            ReportOwnerRules.Apportion(read.Lines, nights, days),
            read.Months,
            own.Select(s => new ReportOwnerUse(s.PropertyId, ReportOwnerRules.NightsWithin(s.StartDate, s.EndDate, days))).ToList(),
            rates);
    }

    private async Task<(decimal Amount, int Owners)> ToTransferAsync(ReportSuiteContext context, ICollection<Guid> ownerIds, CancellationToken ct)
    {
        // The transfers of an owner are not split by house, so what is left to pay is the owner's whole balance.
        var balances = await statements.GetPropertyBalancesAsync(context.Scope.OrgId, null, ct);
        var owed = balances
            .Where(b => ownerIds.Contains(b.OwnerId) && ReportMath.SameCurrency(b.Currency, context.Currency))
            .GroupBy(b => b.OwnerId)
            .Select(g => g.Sum(b => b.Balance))
            .Where(balance => balance > 0m)
            .ToList();
        return (ReportMath.Money(owed.Sum()), owed.Count);
    }

    private async Task<ReportOwnerStatements> StatementsAsync(
        Guid orgId, IReadOnlyList<ReportOwnerLedgerLine> lines, ReportPeriod days, DateOnly today, CancellationToken ct)
    {
        var expected = lines
            .Where(l => new DateOnly(l.Day.Year, l.Day.Month, 1).AddMonths(1) <= today && days.Contains(l.Day))
            .Select(l => (l.OwnerId, l.Day.Year, l.Day.Month))
            .ToHashSet();
        if (expected.Count == 0)
            return new ReportOwnerStatements(0, 0);

        var owners = expected.Select(e => e.OwnerId).Distinct().ToList();
        var from = days.From.Year * 12 + days.From.Month;
        var until = days.To.Year * 12 + days.To.Month;
        var sent = await db.OwnerStatementVersions.AsNoTracking()
            .Where(v => v.OrgId == orgId && owners.Contains(v.PropertyOwnerId) && v.PublishedAt != null
                && v.PeriodYear * 12 + v.PeriodMonth >= from && v.PeriodYear * 12 + v.PeriodMonth <= until)
            .Select(v => new { v.PropertyOwnerId, v.PeriodYear, v.PeriodMonth })
            .Distinct()
            .ToListAsync(ct);
        return new ReportOwnerStatements(sent.Count(s => expected.Contains((s.PropertyOwnerId, s.PeriodYear, s.PeriodMonth))), expected.Count);
    }

    private async Task<IReadOnlyList<ReportExpiringMandate>> ExpiringAsync(
        Guid orgId, IReadOnlyCollection<Guid> holders, IReadOnlyDictionary<Guid, (string? Name, bool Anonymized)> owners, DateOnly today, CancellationToken ct)
    {
        var until = today.AddDays(ReportOwnerRules.ExpiringWithinDays);
        var mandates = await db.OwnerMandates.AsNoTracking()
            .Where(m => m.OrgId == orgId && holders.Contains(m.PropertyOwnerId) && m.ValidTo != null && m.ValidTo >= today && m.ValidTo <= until)
            // A mandate that another one already continues is not about to leave the owner without a contract.
            .Where(m => !db.OwnerMandates.Any(n => n.OrgId == orgId && n.PropertyOwnerId == m.PropertyOwnerId && n.PropertyOwnershipId == m.PropertyOwnershipId
                && n.Id != m.Id && n.ValidFrom > m.ValidFrom && (n.ValidTo == null || n.ValidTo > m.ValidTo)))
            .OrderBy(m => m.ValidTo)
            .ThenBy(m => m.Id)
            .Select(m => new { m.Id, m.PropertyOwnerId, ValidTo = m.ValidTo!.Value })
            .ToListAsync(ct);
        return mandates
            .Select(m => new ReportExpiringMandate(m.Id, m.PropertyOwnerId, owners.TryGetValue(m.PropertyOwnerId, out var o) ? o.Name : null, m.ValidTo))
            .ToList();
    }
}
