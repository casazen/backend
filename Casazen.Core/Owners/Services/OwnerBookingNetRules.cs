using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Services;

namespace Casazen.Core.Owners.Services;

public enum OwnerNetStatus
{
    Estimate,
    Final,
}

public enum OwnerNetLineKind
{
    Stay,
    ChannelCommission,
    Base,
    AgencyCommission,
    Costs,
    Net,
}

public sealed record OwnerNetLine(OwnerNetLineKind Kind, decimal Amount, bool Subtotal = false);

public static class OwnerBookingNetRules
{
    public static OwnerNetLineKind? KindOf(OwnerLedgerEntryType type) => type switch
    {
        OwnerLedgerEntryType.BookingRevenue => OwnerNetLineKind.Stay,
        OwnerLedgerEntryType.ChannelFee => OwnerNetLineKind.ChannelCommission,
        OwnerLedgerEntryType.AgencyCommission or OwnerLedgerEntryType.AgencyVat => OwnerNetLineKind.AgencyCommission,
        OwnerLedgerEntryType.OwnerCharge or OwnerLedgerEntryType.OwnerExpense => OwnerNetLineKind.Costs,
        // The withholding stays in the monthly statement; what the agency bears and the payments are not part of the stay's net.
        _ => null,
    };

    public static IReadOnlyList<OwnerNetLine> Cascade(IEnumerable<(OwnerLedgerEntryType Type, decimal Amount)> entries)
    {
        var sums = entries
            .Select(e => (Kind: KindOf(e.Type), e.Amount))
            .Where(e => e.Kind is not null)
            .GroupBy(e => e.Kind!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(e => e.Amount));
        var stay = sums.GetValueOrDefault(OwnerNetLineKind.Stay);
        var channel = sums.GetValueOrDefault(OwnerNetLineKind.ChannelCommission);
        var agency = sums.GetValueOrDefault(OwnerNetLineKind.AgencyCommission);
        var costs = sums.GetValueOrDefault(OwnerNetLineKind.Costs);
        var baseAmount = stay + channel;
        return
        [
            new(OwnerNetLineKind.Stay, stay),
            new(OwnerNetLineKind.ChannelCommission, channel),
            new(OwnerNetLineKind.Base, baseAmount, true),
            new(OwnerNetLineKind.AgencyCommission, agency),
            new(OwnerNetLineKind.Costs, costs),
            new(OwnerNetLineKind.Net, baseAmount + agency + costs, true),
        ];
    }

    public static IReadOnlyList<OwnerNetCost> CostsOf(IEnumerable<OwnerLedgerEntry> entries) =>
        entries
            .Where(e => KindOf(e.EntryType) == OwnerNetLineKind.Costs && e.SourceType != OwnerLedgerSourceType.OwnerCharge)
            .GroupBy(e => (Kind: CostKindOf(e), e.Description))
            .Select(g => new OwnerNetCost(g.Key.Kind, g.Key.Description, g.Sum(e => e.Amount)))
            .Where(c => c.Amount != 0m)
            .OrderBy(c => c.Kind)
            .ThenBy(c => c.Description, StringComparer.Ordinal)
            .ToList();

    private static OwnerNetCostKind CostKindOf(OwnerLedgerEntry entry) => entry.SourceType switch
    {
        OwnerLedgerSourceType.CleaningRequest => OwnerNetCostKind.Cleaning,
        OwnerLedgerSourceType.MandateFlatFee when entry.SourceReference == OwnerLedgerFlatFees.Cleaning => OwnerNetCostKind.Cleaning,
        OwnerLedgerSourceType.MandateFlatFee when entry.SourceReference == OwnerLedgerFlatFees.Linen => OwnerNetCostKind.Linen,
        OwnerLedgerSourceType.Payment => OwnerNetCostKind.PaymentFee,
        _ => OwnerNetCostKind.Other,
    };

    public static decimal NetOf(IReadOnlyList<OwnerNetLine> lines) => lines.Single(l => l.Kind == OwnerNetLineKind.Net).Amount;

    public static int NightsWithin(DateOnly arrival, DateOnly departure, DateOnly from, DateOnly to)
    {
        var start = arrival > from ? arrival : from;
        var end = departure < to.AddDays(1) ? departure : to.AddDays(1);
        return Math.Max(0, end.DayNumber - start.DayNumber);
    }
}
