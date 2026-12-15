using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Settlement;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class OwnerAccountingService
{
    public const string SettlementRuleVersionPrefix = "settlement-rule:";

    public const string PropertyChannelRulePrefix = "property-channel-rule:";

    public const string BookingComCityDefault = "channel-default-city";

    private async Task<SettlementConfig> SettlementConfigAsync(Guid orgId, CancellationToken ct)
    {
        var rules = await db.PropertySettlementRules.AsNoTracking().Where(r => r.OrgId == orgId).ToListAsync(ct);
        var items = await db.PropertyBookingRevenueItems.AsNoTracking().Where(r => r.OrgId == orgId).ToListAsync(ct);
        var charges = await db.OwnerPercentCharges.AsNoTracking().Where(r => r.OrgId == orgId).ToListAsync(ct);
        var commissions = await db.PropertyChannelCommissions.AsNoTracking().Where(r => r.OrgId == orgId).ToListAsync(ct);
        return new SettlementConfig(
            true,
            rules.ToLookup(r => r.PropertyId),
            items.ToLookup(r => r.PropertyId),
            charges.ToLookup(r => r.PropertyId),
            commissions.ToLookup(r => r.PropertyId));
    }

    /// <summary>
    /// How the row of the property in force for the stay splits it, or <c>null</c> when the property has no row for its channel and day: the stay then follows the
    /// owner's mandate, as before the rows existed.
    /// </summary>
    private static SettlementOutcome? SettleOf(PlanInputs inputs, StaySource stay, decimal channelCommission)
    {
        if (!inputs.Settlement.Enabled)
            return null;

        var facts = stay.ToSettlement(channelCommission);
        var rule = OwnerSettlementRules.RuleFor(inputs.Settlement.Rules[stay.PropertyId], facts);
        if (rule is null)
            return null;

        return OwnerSettlementRules.Split(rule, facts, OwnerSettlementRules.ItemsFor(inputs.Settlement.Items[stay.PropertyId], facts));
    }

    /// <summary>The portal's commission of the property for the stay's channel (it wins over the agency's rule), or <c>null</c>.</summary>
    private static ChannelFee? PropertyChannelFeeOf(PlanInputs inputs, StaySource stay)
    {
        if (!inputs.Settlement.Enabled)
            return null;

        var day = DateOnly.FromDateTime(stay.CheckOut);
        var own = inputs.Settlement.ChannelCommissions[stay.PropertyId]
            .Where(c => c.Channel == stay.Channel && c.ValidFrom <= day && (c.ValidTo is not { } last || last >= day))
            .MaxBy(c => c.ValidFrom);
        if (own is null)
            return null;

        var amount = Round(stay.Gross * own.Percent / 100m);
        // An explicit zero takes precedence over the agency and city defaults as well.
        return new ChannelFee(amount, PropertyChannelRulePrefix + own.Id.ToString("D"), "fee:" + stay.Id.ToString("N") + ":prop:" + own.Id.ToString("N"));
    }

    /// <summary>
    /// Booking.com keeps 18% in the cities of its list: with the rows on and no rule of the agency for the channel, the configured default of 15% becomes 18% there.
    /// </summary>
    private static ChannelCommissionTerms? CityTerms(PlanInputs inputs, StaySource stay, ChannelCommissionTerms? terms)
    {
        if (!inputs.Settlement.Enabled || terms is null || terms.RuleId is not null || stay.Source != BookingSource.BookingCom
            || !OwnerSettlementRules.IsBookingComEighteenPercentCity(stay.City, stay.Country))
            return terms;

        return terms with { Percent = Math.Max(terms.Percent, OwnerSettlementRules.BookingComCityPercent) };
    }

    /// <summary>The commission of the reservation, or the one the rules give, without telling a missing one (the stay's own posting tells it once).</summary>
    private static decimal QuietChannelCommission(PlanInputs inputs, StaySource stay)
    {
        if (stay.OtaCommission is { } payload)
            return Math.Max(0m, payload);
        if (PropertyChannelFeeOf(inputs, stay) is { } own)
            return own.Amount;
        if (!FiscalCopy.IsOtaBookingSource(stay.Source))
            return 0m;

        var terms = CityTerms(inputs, stay, ChannelCommissionRules.TermsOn(inputs.ChannelRules, inputs.Defaults, stay.Source, DateOnly.FromDateTime(stay.CheckOut)));
        return terms is null ? 0m : Round(OwnerLedgerRules.CommissionBaseOf(terms.Base, stay.Gross, stay.Gross, stay.CleaningFee) * terms.Percent / 100m);
    }

    private static bool OverridesManagerFee(OwnerMandate? mandate, Share share) =>
        mandate?.PropertyOwnershipId is { } ownership && ownership == share.OwnershipId
        && mandate.PropertyOwnerId == share.OwnerId && !string.IsNullOrWhiteSpace(mandate.MandatePdfUrl);

    private static decimal? ShareWithholdingBase(SettlementOutcome? settlement, decimal fraction, decimal? original,
        decimal revenue, IReadOnlyList<Share> shares, int index, OwnerMandate? mandate, decimal amount, decimal gross, decimal cleaning)
    {
        if (settlement?.BaseBeforeManagerFee is { } before && OverridesManagerFee(mandate, shares[index]))
        {
            var fee = MandateFee(shares, index, mandate!, amount, gross, cleaning);
            original = Math.Max(0m, Split(Round(Math.Max(0m, before) * fraction), shares)[index] - fee);
        }
        return original == revenue ? null : original;
    }

    /// <summary>
    /// The lines a settlement row gives one share of a stay: the commission of the manager on the row's base and the portal's commission split between the owner
    /// (a <see cref="OwnerLedgerEntryType.ChannelFee"/>) and the manager (for information). <paramref name="fraction"/> is the part of the stay a payment carries.
    /// </summary>
    private static void AddSettlementLines(
        PlanInputs inputs,
        Source revenueSource,
        IReadOnlyList<Share> shares,
        int index,
        SettlementOutcome outcome,
        decimal fraction,
        ChannelFee? fee,
        Source? feeSource,
        OwnerContext context,
        OwnerMandate? mandate,
        decimal amount,
        decimal stayGross,
        decimal stayCleaning)
    {
        var ruleVersion = SettlementRuleVersionPrefix + outcome.RuleId.ToString("D");
        var commission = Round(outcome.ManagerCommission * fraction);
        // A documented ownership mandate replaces only this share's management commission.
        // Zero is contractual too. The portal split below always uses the settlement rule.
        if (OverridesManagerFee(mandate, shares[index]))
            AddCommission(inputs, revenueSource, shares, index, mandate!, amount, stayGross, stayCleaning, context);
        else if (commission > 0m)
        {
            inputs.Builder.Add(
                revenueSource with { Type = OwnerLedgerEntryType.AgencyCommission, RuleVersion = ruleVersion, WithholdingBase = null },
                shares[index],
                -Split(commission, shares)[index],
                context);
        }

        if (fee is null || feeSource is null)
            return;

        if (outcome.OwnerChannelCommission > 0m)
        {
            inputs.Builder.Add(
                feeSource with { Type = OwnerLedgerEntryType.ChannelFee, Group = fee.Group, SourceAmount = -outcome.OwnerChannelCommission, RuleVersion = ruleVersion },
                shares[index],
                -Split(outcome.OwnerChannelCommission, shares)[index],
                context);
        }

        if (outcome.ManagerChannelCommission > 0m)
        {
            inputs.Builder.Add(
                feeSource with
                {
                    Type = OwnerLedgerEntryType.ChannelFeeBorneByAgency,
                    Group = fee.Group + ":pm",
                    SourceAmount = -outcome.ManagerChannelCommission,
                    RuleVersion = ruleVersion,
                },
                shares[index],
                -Split(outcome.ManagerChannelCommission, shares)[index],
                context);
        }
    }

    /// <summary>Adds the bases a stay gives the percentage charges of its property to the month of each owner's share.</summary>
    private static void AccumulatePercentCharges(PlanInputs inputs, StaySource stay, IReadOnlyList<Share> shares)
    {
        if (!inputs.Settlement.Enabled)
            return;

        var charges = inputs.Settlement.Charges[stay.PropertyId].ToList();
        if (charges.Count == 0)
            return;

        var facts = stay.ToSettlement(QuietChannelCommission(inputs, stay));
        var bases = OwnerSettlementRules.PercentChargeBases(OwnerSettlementRules.ChargesFor(charges, facts), facts);
        foreach (var (charge, basis) in bases)
        {
            foreach (var share in shares)
            {
                var key = (charge.Id, share.OwnerId, share.OwnershipId);
                if (!inputs.PercentCharges.TryGetValue(key, out var accumulator))
                {
                    accumulator = new PercentChargeAccumulator(charge, share, stay.PropertyId, StayCurrency.Normalize(stay.Currency));
                    inputs.PercentCharges[key] = accumulator;
                }

                accumulator.Base += basis * share.Percent / 100m;
                accumulator.Stays += share.Percent / 100m;
                var day = DateOnly.FromDateTime(stay.CheckOut);
                if (day > accumulator.LastDay)
                    accumulator.LastDay = day;
            }
        }
    }

    /// <summary>
    /// The percentage charges of the month («Addebiti mensili automatici in percentuale»): one charge per row and owner, on the sum of the bases of the month, with its
    /// VAT inside (the owner invoice takes the VAT out of it at the row's rate).
    /// </summary>
    private async Task PlanPercentChargesAsync(PlanInputs inputs, CancellationToken ct)
    {
        var month = string.Create(CultureInfo.InvariantCulture, $"{inputs.Period.Year:D4}-{inputs.Period.Month:D2}");
        foreach (var accumulator in inputs.PercentCharges.Values.OrderBy(a => a.Charge.SortOrder).ThenBy(a => a.Charge.Id).ThenBy(a => a.Share.OwnerId))
        {
            var amount = OwnerSettlementRules.PercentChargeOf(accumulator.Charge, accumulator.Base, accumulator.Stays);
            if (amount is null)
                continue;

            var context = await ContextAsync(inputs.OrgId, accumulator.Share.OwnerId, inputs.Period, inputs.Plan, inputs.Contexts, ct);
            var day = accumulator.LastDay;
            var source = new Source(
                OwnerLedgerEntryType.OwnerCharge, OwnerLedgerSourceType.PercentCharge, accumulator.Charge.Id, month,
                "pct:" + accumulator.Charge.Id.ToString("N") + ":" + (accumulator.Share.OwnershipId ?? accumulator.Share.OwnerId).ToString("N") + ":" + month,
                accumulator.PropertyId, accumulator.Currency, -amount.Total, day, day, null, day, accumulator.Charge.Description,
                RuleVersion: PercentChargeRuleVersion(amount.VatPercent));
            inputs.Builder.Add(source, new Share(accumulator.Share.OwnerId, accumulator.Share.OwnershipId, 100m), -amount.Total, context);
        }
    }

    public const string PercentChargeRulePrefix = "percent-charge-vat:";

    /// <summary>The VAT rate inside a percentage charge, kept on its line so the owner invoice takes it out at the row's rate even after the row changes.</summary>
    public static string PercentChargeRuleVersion(decimal vatPercent) =>
        PercentChargeRulePrefix + vatPercent.ToString("0.####", CultureInfo.InvariantCulture);

    public static decimal? PercentChargeVatOf(string? ruleVersion) =>
        ruleVersion is not null && ruleVersion.StartsWith(PercentChargeRulePrefix, StringComparison.Ordinal)
        && decimal.TryParse(ruleVersion[PercentChargeRulePrefix.Length..], NumberStyles.Number, CultureInfo.InvariantCulture, out var rate)
            ? rate
            : null;

    private sealed record SettlementConfig(
        bool Enabled,
        ILookup<Guid, PropertySettlementRule> Rules,
        ILookup<Guid, PropertyBookingRevenueItem> Items,
        ILookup<Guid, OwnerPercentCharge> Charges,
        ILookup<Guid, PropertyChannelCommission> ChannelCommissions)
    {
        public static SettlementConfig Empty { get; } = new(
            false,
            Array.Empty<PropertySettlementRule>().ToLookup(r => r.PropertyId),
            Array.Empty<PropertyBookingRevenueItem>().ToLookup(r => r.PropertyId),
            Array.Empty<OwnerPercentCharge>().ToLookup(r => r.PropertyId),
            Array.Empty<PropertyChannelCommission>().ToLookup(r => r.PropertyId));
    }

    private sealed class PercentChargeAccumulator(OwnerPercentCharge charge, Share share, Guid propertyId, string currency)
    {
        public OwnerPercentCharge Charge { get; } = charge;

        public Share Share { get; } = share;

        public Guid PropertyId { get; } = propertyId;

        public string Currency { get; } = currency;

        public decimal Base { get; set; }

        public decimal Stays { get; set; }

        public DateOnly LastDay { get; set; } = DateOnly.MinValue;
    }
}
