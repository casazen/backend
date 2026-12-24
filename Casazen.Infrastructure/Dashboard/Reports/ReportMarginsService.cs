using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.ServiceRequests.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Dashboard.Reports;

public sealed class ReportMarginsService(
    AppDbContext db,
    IReportSuiteReader reader,
    IReportCommissionReader commissions,
    ICleaningCostSource cleanings,
    IOwnerReportLedger ledger) : IReportMarginsService, IReportAgencyShareReader
{
    public async Task<ReportMarginsView> GetAsync(ReportSuiteContext context, bool ownersHidden, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var facts = await FactsAsync(context, context.Period, ct);
        var listed = context.ListedIds.Count;
        var before = context.Comparison is { } comparison ? await FactsAsync(context, comparison, ct) : null;
        var active = facts.Stays.Select(s => s.PropertyId)
            .Concat(facts.Costs.Select(c => c.PropertyId))
            .Concat(facts.Owners.Select(o => o.PropertyId))
            .ToHashSet();
        var properties = context.Properties.Where(p => p.Listed || active.Contains(p.Id)).ToDictionary(p => p.Id, p => p.Name);
        return new ReportMarginsView(
            ReportMarginRules.TotalOf(facts, listed, ownersHidden),
            before is null ? null : ReportMarginRules.TotalOf(before, listed, ownersHidden),
            ReportMarginRules.RowsOf(facts, properties, ownersHidden),
            ReportMarginRules.TopCostsOf(facts, properties),
            ownersHidden ? null : facts.Months,
            ReportMarginRules.GapsOf(facts),
            ownersHidden);
    }

    public async Task<ReportAgencyShare> AgencyShareAsync(
        ReportSuiteContext context, HostDashboardPeriod period, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var facts = await FactsAsync(context, period, cancellationToken);
        var total = ReportMarginRules.TotalOf(facts, context.ListedIds.Count, false);
        var gaps = ReportMarginRules.GapsOf(facts);
        return new ReportAgencyShare(total.Amounts.ToAgency, facts.Months is { Open.Count: > 0 } || gaps.StaysWithEstimatedChannelCost > 0);
    }

    private async Task<ReportMarginFacts> FactsAsync(ReportSuiteContext context, HostDashboardPeriod period, CancellationToken ct)
    {
        var orgId = context.Scope.OrgId;
        var days = ReportPeriod.Of(period);
        var stays = await reader.StaysAsync(context, period, ct);
        var kept = await commissions.CommissionsAsync(context, period, ct);
        var cleaningFees = await db.ReportBookings(context).ConfirmedIn(period)
            .Where(b => b.CleaningFee > 0m)
            .Select(b => new { b.Id, b.CleaningFee })
            .ToDictionaryAsync(b => b.Id, b => b.CleaningFee, ct);

        var owners = await ledger.ReadAsync(orgId, context.PropertyIds, days, ct);
        var nights = stays.ToDictionary(s => s.Id, s => new ReportStayNights(DateOnly.FromDateTime(s.CheckIn), DateOnly.FromDateTime(s.CheckOut)));
        var shares = ReportOwnerRules.SharesOf(ReportOwnerRules.Apportion(owners.Lines, nights, days), context.Currency);

        return new ReportMarginFacts(
            stays.Select(stay =>
            {
                decimal Part(decimal amount) => StayKpiRules.RevenueInPeriod(amount, stay.CheckIn, stay.CheckOut, period.From, period.To);
                var commission = kept.GetValueOrDefault(stay.Id);
                return new ReportMarginStay(
                    stay.PropertyId,
                    Part(stay.Price),
                    Part(cleaningFees.GetValueOrDefault(stay.Id)),
                    commission?.Amount is { } amount ? Part(amount) : null,
                    commission?.Estimated == true);
            }).ToList(),
            [.. await CleaningCostsAsync(orgId, context.PropertyIds, days, ct), .. await InterventionCostsAsync(orgId, context.PropertyIds, days, ct)],
            shares,
            owners.Months,
            context.Currency);
    }

    private async Task<IEnumerable<ReportMarginCost>> CleaningCostsAsync(
        Guid orgId, IReadOnlyList<Guid> properties, ReportPeriod days, CancellationToken ct)
    {
        var done = await cleanings.GetCompletedAsync(orgId, properties, days.From, days.To, ct);
        return done.Select(c => new ReportMarginCost(
            c.SourceId, c.PropertyId, c.CompletedOn, ServiceCategories.Cleaning, null, null,
            // Zero is how the source says that nobody stated the cost.
            c.AmountCents > 0 ? c.AmountCents / 100m : null, c.Currency));
    }

    private async Task<IEnumerable<ReportMarginCost>> InterventionCostsAsync(
        Guid orgId, IReadOnlyList<Guid> properties, ReportPeriod days, CancellationToken ct)
    {
        var from = RomeCalendar.StartOfDayUtc(days.From);
        var until = RomeCalendar.StartOfDayUtc(days.To.AddDays(1));
        var rows = await db.ServiceRequests.AsNoTracking()
            .OnlyVisibleToHost()
            .Where(r => r.OrgId == orgId
                && r.RentalContext != ServiceRequestRentalContext.Showcase
                && r.PropertyId != null && properties.Contains(r.PropertyId.Value)
                && r.Category != ServiceCategories.Cleaning
                // The guest pays these on top of the stay: neither the price nor the cost is in the revenue of the report.
                && !r.ChargeToGuest
                && (r.Status == ServiceRequestStatus.Completato || r.Status == ServiceRequestStatus.Pagato)
                && (r.CompletedAt ?? r.PaidAt ?? r.UpdatedAt) >= from
                && (r.CompletedAt ?? r.PaidAt ?? r.UpdatedAt) < until)
            .Select(r => new
            {
                r.Id,
                PropertyId = r.PropertyId!.Value,
                At = r.CompletedAt ?? r.PaidAt ?? r.UpdatedAt,
                r.Category,
                r.ServiceNameSnapshot,
                Supplier = r.SupplierOrg.DisplayName != "" ? r.SupplierOrg.DisplayName : r.SupplierOrg.Name,
                Cents = r.FinalAmountCents ?? r.QuotedAmountCents,
                r.Currency,
            })
            .ToListAsync(ct);
        return rows.Select(r => new ReportMarginCost(
            r.Id, r.PropertyId, RomeCalendar.DateInRome(r.At), r.Category, r.ServiceNameSnapshot, r.Supplier,
            r.Cents is { } cents ? cents / 100m : null, r.Currency));
    }
}
