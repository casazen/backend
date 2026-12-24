using Casazen.Core.Suppliers;

namespace Casazen.Core.Dashboard.Reports;

public sealed record ReportMarginStay(
    Guid PropertyId, decimal Revenue, decimal CleaningFee, decimal? ChannelCost, bool ChannelCostEstimated);

public sealed record ReportMarginCost(
    Guid Id, Guid PropertyId, DateOnly Day, string Category, string? Name, string? Supplier, decimal? Amount, string? Currency);

public sealed record ReportMarginOwnerShare(Guid PropertyId, decimal Net, decimal CleaningRecharged);

public sealed record ReportMarginMonths(int Closed, int Total, IReadOnlyList<DateOnly> Open);

public sealed record ReportMarginFacts(
    IReadOnlyCollection<ReportMarginStay> Stays,
    IReadOnlyCollection<ReportMarginCost> Costs,
    IReadOnlyCollection<ReportMarginOwnerShare> Owners,
    ReportMarginMonths? Months,
    string Currency);

public sealed record ReportMarginAmounts(
    int StayCount,
    decimal Revenue,
    decimal ChannelCosts,
    decimal ServiceCosts,
    decimal? ToOwners,
    decimal? ToAgency)
{
    public decimal? Margin => ToAgency is { } kept ? ReportMath.Ratio(kept, Revenue) : null;
}

public sealed record ReportMarginTotals(
    ReportMarginAmounts Amounts,
    decimal? AgencyPerProperty,
    decimal? ServiceCostPerStay,
    decimal? CleaningRecovered,
    int ExtraordinaryCount,
    decimal ExtraordinaryAmount);

public sealed record ReportMarginRow(Guid PropertyId, string PropertyName, ReportMarginAmounts Amounts);

public sealed record ReportMarginTopCost(
    Guid Id, Guid PropertyId, string PropertyName, DateOnly Day, string Category, string? Name, string? Supplier, decimal Amount);

public sealed record ReportMarginGaps(int StaysWithoutChannelCost, int StaysWithEstimatedChannelCost, int CostsWithoutAmount, int CostsInOtherCurrency);

public sealed record ReportMarginsView(
    ReportMarginTotals Total,
    ReportMarginTotals? Previous,
    IReadOnlyList<ReportMarginRow> Rows,
    IReadOnlyList<ReportMarginTopCost> TopCosts,
    ReportMarginMonths? Months,
    ReportMarginGaps Gaps,
    bool OwnersHidden);

public static class ReportMarginRules
{
    public const int TopCostCount = 3;

    private static readonly string[] RoutineCategories = [ServiceCategories.Cleaning, ServiceCategories.Laundry, ServiceCategories.Linen];

    public static bool IsRoutine(string category) => RoutineCategories.Contains(ServiceCategories.Normalize(category));

    public static ReportMarginTotals TotalOf(ReportMarginFacts facts, int propertyCount, bool ownersHidden)
    {
        ArgumentNullException.ThrowIfNull(facts);

        var counted = facts.Costs.Where(c => IsCounted(c, facts.Currency)).ToList();
        var amounts = AmountsOf(facts.Stays, counted, facts.Owners, ownersHidden);
        var routine = counted.Where(c => IsRoutine(c.Category)).Sum(c => c.Amount!.Value);
        var recovered = facts.Stays.Sum(s => s.CleaningFee) + facts.Owners.Sum(o => o.CleaningRecharged);
        var extraordinary = counted.Where(c => !IsRoutine(c.Category)).ToList();
        return new ReportMarginTotals(
            amounts,
            amounts.ToAgency is { } kept ? ReportMath.Average(kept, propertyCount) : null,
            ReportMath.Average(amounts.ServiceCosts, amounts.StayCount),
            // The owner's part of the recovery is an owner figure: without it the share would look lower than it is.
            ownersHidden || ReportMath.Ratio(recovered, routine) is not { } share ? null : Math.Min(1m, share),
            extraordinary.Count,
            ReportMath.Money(extraordinary.Sum(c => c.Amount!.Value)));
    }

    public static IReadOnlyList<ReportMarginRow> RowsOf(
        ReportMarginFacts facts, IReadOnlyDictionary<Guid, string> properties, bool ownersHidden)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(properties);

        var stays = facts.Stays.ToLookup(s => s.PropertyId);
        var costs = facts.Costs.Where(c => IsCounted(c, facts.Currency)).ToLookup(c => c.PropertyId);
        var owners = facts.Owners.ToLookup(o => o.PropertyId);
        return properties
            .Select(p => new ReportMarginRow(
                p.Key, p.Value, AmountsOf(stays[p.Key].ToList(), costs[p.Key].ToList(), owners[p.Key].ToList(), ownersHidden)))
            .OrderByDescending(r => r.Amounts.Revenue)
            .ThenBy(r => r.PropertyName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.PropertyId)
            .ToList();
    }

    public static IReadOnlyList<ReportMarginTopCost> TopCostsOf(ReportMarginFacts facts, IReadOnlyDictionary<Guid, string> properties)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(properties);

        return facts.Costs
            .Where(c => IsCounted(c, facts.Currency) && !IsRoutine(c.Category) && c.Amount > 0m && properties.ContainsKey(c.PropertyId))
            .OrderByDescending(c => c.Amount)
            .ThenByDescending(c => c.Day)
            .ThenBy(c => c.Id)
            .Take(TopCostCount)
            .Select(c => new ReportMarginTopCost(
                c.Id, c.PropertyId, properties[c.PropertyId], c.Day, c.Category, c.Name, c.Supplier, ReportMath.Money(c.Amount!.Value)))
            .ToList();
    }

    public static ReportMarginGaps GapsOf(ReportMarginFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);

        return new ReportMarginGaps(
            facts.Stays.Count(s => s.ChannelCost is null),
            facts.Stays.Count(s => s.ChannelCost is not null && s.ChannelCostEstimated),
            facts.Costs.Count(c => c.Amount is null),
            facts.Costs.Count(c => c.Amount is not null && !ReportMath.SameCurrency(c.Currency, facts.Currency)));
    }

    private static bool IsCounted(ReportMarginCost cost, string currency) =>
        cost.Amount is not null && ReportMath.SameCurrency(cost.Currency, currency);

    private static ReportMarginAmounts AmountsOf(
        IReadOnlyCollection<ReportMarginStay> stays,
        IReadOnlyCollection<ReportMarginCost> costs,
        IReadOnlyCollection<ReportMarginOwnerShare> owners,
        bool ownersHidden)
    {
        var revenue = ReportMath.Money(stays.Sum(s => s.Revenue));
        var channels = ReportMath.Money(stays.Sum(s => s.ChannelCost ?? 0m));
        var services = ReportMath.Money(costs.Sum(c => c.Amount!.Value));
        if (ownersHidden)
            return new ReportMarginAmounts(stays.Count, revenue, channels, services, null, null);

        var toOwners = ReportMath.Money(owners.Sum(o => o.Net));
        return new ReportMarginAmounts(stays.Count, revenue, channels, services, toOwners, revenue - channels - services - toOwners);
    }
}
