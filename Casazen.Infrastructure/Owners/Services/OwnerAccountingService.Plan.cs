using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Regulatory;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Settlement;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class OwnerAccountingService
{
    private static readonly BookingSource[] PortalSources = [.. ChannelCommissionRules.Portals];

    private async Task<Plan> PlanAsync(Guid orgId, Period period, CancellationToken ct, SettlementPreviewInput? preview = null, Guid? onlyPropertyId = null)
    {
        var plan = new Plan();
        var propertyId = preview?.PropertyId ?? onlyPropertyId;

        var payments = await db.Payments.AsNoTracking()
            .Where(p => p.OrgId == orgId && (propertyId == null || p.Booking.PropertyId == propertyId) && CollectedStatuses.Contains(p.Status) && p.ProcessedAt != null && p.ProcessedAt < period.EndUtc
                && (p.ProcessedAt >= period.StartUtc || (p.Booking.CheckOutDate >= period.StartUtc && p.Booking.CheckOutDate < period.EndUtc)))
            .Select(p => new PaymentSource(
                p.Id, p.BookingId, p.Booking.PropertyId, p.Amount, p.Amount - p.RefundedAmount, p.ProcessedAt!.Value,
                p.Booking.CheckInDate, p.Booking.CheckOutDate, p.Booking.Property.Currency,
                p.Booking.TouristTax, p.Booking.TotalPrice, p.Booking.BasePrice, p.Booking.CleaningFee, p.ProviderFeeAmount, p.ProviderBalanceCurrency,
                p.Booking.Status, p.Booking.NoShowAt,
                new StaySource(
                    p.BookingId, p.Booking.PropertyId, p.Booking.Source, p.Booking.BasePrice, p.Booking.CleaningFee, p.Booking.OtaCommission, p.Booking.CheckInDate,
                    p.Booking.CheckOutDate, p.Booking.Property.Currency, true, p.Booking.TotalPrice, p.Booking.TouristTax, p.Booking.PriceOverridden,
                    p.Booking.ChannelLabel, p.Booking.CreatedAt, p.Booking.NumberOfGuests, p.Booking.Property.City, p.Booking.Property.Country)))
            .ToListAsync(ct);

        // The stays that check out in the month (E13/F01/US01/T02): the active bookings only («active» is the one definition of the code, a status that owes the
        // police communication and no no-show: AlloggiatiStatusRules, never a list of its own). A stay without a collected payment (a portal, the agency's own
        // site, a booking entered by hand) is posted from its amounts; every one of them gets the flat fees of the mandate.
        var stays = await db.Bookings.AsNoTracking()
            .Where(b => b.OrgId == orgId && (propertyId == null || b.PropertyId == propertyId) && b.CheckOutDate >= period.StartUtc && b.CheckOutDate < period.EndUtc
                && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt == null)
            .Select(b => new StaySource(
                b.Id, b.PropertyId, b.Source, b.BasePrice, b.CleaningFee, b.OtaCommission, b.CheckInDate, b.CheckOutDate, b.Property.Currency,
                b.Payments.Any(p => CollectedStatuses.Contains(p.Status) && p.ProcessedAt != null), b.TotalPrice, b.TouristTax, b.PriceOverridden,
                b.ChannelLabel, b.CreatedAt, b.NumberOfGuests, b.Property.City, b.Property.Country))
            .ToListAsync(ct);

        var bookingIds = payments.Select(p => p.BookingId).Distinct().ToList();
        var feeBookings = (await db.Bookings.AsNoTracking()
                .Where(b => bookingIds.Contains(b.Id) && AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt == null
                    && (PortalSources.Contains(b.Source) || (b.OtaCommission > 0m && b.OtaCommissionIncludedInPayments == true)))
                .Select(b => new
                {
                    Stay = new StaySource(
                        b.Id, b.PropertyId, b.Source, b.BasePrice, b.CleaningFee, b.OtaCommission, b.CheckInDate, b.CheckOutDate, b.Property.Currency, true,
                        b.TotalPrice, b.TouristTax, b.PriceOverridden, b.ChannelLabel, b.CreatedAt, b.NumberOfGuests, b.Property.City, b.Property.Country),
                    FirstPaymentId = b.Payments
                        .Where(p => (p.Status == PaymentStatus.Completed || p.Status == PaymentStatus.PartiallyRefunded) && p.ProcessedAt != null)
                        .OrderBy(p => p.ProcessedAt)
                        .ThenBy(p => p.Id)
                        .Select(p => p.Id)
                        .FirstOrDefault(),
                })
                .ToListAsync(ct))
            .ToDictionary(b => b.Stay.Id, b => new FeeBooking(b.Stay, b.FirstPaymentId));

        var recognizedFromBooking = await StaysPostedFromBookingElsewhereAsync(orgId, period, bookingIds, ct);

        var charges = await db.OwnerCharges.AsNoTracking()
            .Where(c => c.OrgId == orgId && (propertyId == null || c.PropertyId == propertyId) && c.Status == OwnerChargeStatus.Approved && c.EffectiveFrom <= period.Last
                && (c.EffectiveTo == null || c.EffectiveTo >= period.First))
            .ToListAsync(ct);

        var wireSources = await db.WireBatchStatements.AsNoTracking()
            .Where(w => propertyId == null && w.OrgId == orgId && w.WireBatch.Status == WireBatchStatus.Paid && w.WireBatch.PaidAt >= period.StartUtc
                && w.WireBatch.PaidAt < period.EndUtc && w.OwnerStatement.NetPayable > 0m)
            .Select(w => new WireSource(
                w.Id, w.WireBatchId, w.WireBatch.PaidAt!.Value, w.WireBatch.Currency, w.OwnerStatement.PropertyOwnerId, w.OwnerStatement.PropertyId,
                w.OwnerStatement.NetPayable, w.OwnerStatement.Year, w.OwnerStatement.Month))
            .ToListAsync(ct);
        var settledByPayout = wireSources.Count == 0 ? new HashSet<(Guid, int, int)>() : await PayoutSettledMonthsAsync(orgId, ct);
        var wires = wireSources.Where(w => !settledByPayout.Contains((w.OwnerId, w.StatementYear, w.StatementMonth))).ToList();

        var mandates = await db.OwnerMandates.AsNoTracking()
            .Where(m => m.OrgId == orgId)
            .ToListAsync(ct);
        var cleanings = await ReadCleaningsAsync(orgId, period, mandates, ct);
        if (propertyId is not null)
            cleanings = cleanings.Where(c => c.PropertyId == propertyId).ToList();

        plan.InterventionsPlanned = featureFlags?.IsEnabled(FeatureFlags.InterventionPayer) == true;
        var interventions = plan.InterventionsPlanned ? await ReadOwnerPaidInterventionsAsync(orgId, period, propertyId, ct) : [];

        var propertyIds = payments.Select(p => p.PropertyId)
            .Concat(charges.Select(c => c.PropertyId))
            .Concat(stays.Select(s => s.PropertyId))
            .Concat(cleanings.Select(c => c.PropertyId))
            .Concat(interventions.Select(i => i.PropertyId))
            .Distinct()
            .ToList();
        var ownerships = await db.PropertyOwnerships.AsNoTracking()
            .Where(o => o.OrgId == orgId && propertyIds.Contains(o.PropertyId))
            .ToListAsync(ct);
        foreach (var group in ownerships.GroupBy(o => o.PropertyOwnerId))
            plan.OwnerProperties[group.Key] = group.Select(o => o.PropertyId).ToHashSet();

        var channelRules = await db.OrgChannelCommissionRules.AsNoTracking()
            .Where(r => r.OrgId == orgId)
            .ToListAsync(ct);

        var portalAccounts = holders is null ? PortalAccountHolders.Defaults : await holders.ForOrgAsync(orgId, ct);

        var earliest = payments.Select(p => DateOnly.FromDateTime(p.PaidAt)).Append(period.First).Min().AddDays(-FxMaxAgeDays);
        var rates = await db.OwnerFxRates.AsNoTracking()
            .Where(r => r.OrgId == orgId && r.RateDate >= earliest && r.RateDate <= period.Last)
            .ToListAsync(ct);

        plan.ClosedOwners.UnionWith(await db.OwnerClosePeriods.AsNoTracking()
            .Where(p => p.OrgId == orgId && p.PeriodYear == period.Year && p.PeriodMonth == period.Month && p.Status == OwnerClosePeriodStatus.Closed)
            .Select(p => p.PropertyOwnerId)
            .ToListAsync(ct));

        var contexts = new Dictionary<Guid, OwnerContext>();
        var builder = new PlanBuilder(orgId, plan, rates, period);
        var settlement = preview?.Config ?? (featureFlags?.IsEnabled(FeatureFlags.OwnerSettlementRules) == true
            ? await SettlementConfigAsync(orgId, ct)
            : SettlementConfig.Empty);
        var inputs = new PlanInputs(
            orgId, period, plan, builder, contexts, ownerships, mandates, channelRules, accountingOptions?.Value ?? new OwnerAccountingOptions(), portalAccounts, settlement);

        foreach (var payment in payments)
        {
            if (recognizedFromBooking.Contains(payment.BookingId))
                continue;

            await PlanPaymentAsync(inputs, payment, feeBookings.GetValueOrDefault(payment.BookingId), ct);
        }

        foreach (var stay in stays)
            await PlanStayAsync(inputs, stay, ct);

        await PlanPercentChargesAsync(inputs, ct);

        await PlanCleaningsAsync(inputs, cleanings, ct);

        await PlanInterventionsAsync(inputs, interventions, ct);

        foreach (var charge in charges)
        {
            var day = OccurrenceIn(charge, period);
            if (day is null)
                continue;
            List<Share>? shares = charge.PropertyOwnerId is { } single ? [new Share(single, null, 100m)] : SharesOn(plan, ownerships, charge.PropertyId, day.Value, charge.Id);
            if (shares is null)
                continue;

            var month = string.Create(CultureInfo.InvariantCulture, $"{period.Year:D4}-{period.Month:D2}");
            // A fixed revenue with its VAT («Ricavi fissi») is debited gross, and its rule version carries the rate so the owner invoice takes the VAT out of it.
            var vatPercent = charge.Kind == OwnerChargeKind.Charge && charge.VatPercent is > 0m ? charge.VatPercent : null;
            var gross = vatPercent is { } rate ? Round(charge.Amount * (1m + rate / 100m)) : charge.Amount;
            var split = Split(gross, shares);
            for (var i = 0; i < shares.Count; i++)
            {
                var context = await ContextAsync(orgId, shares[i].OwnerId, period, plan, contexts, ct);
                var source = new Source(
                    charge.Kind == OwnerChargeKind.Expense ? OwnerLedgerEntryType.OwnerExpense : OwnerLedgerEntryType.OwnerCharge,
                    OwnerLedgerSourceType.OwnerCharge, charge.Id, month, "charge:" + charge.Id.ToString("N") + ":" + month,
                    charge.PropertyId, StayCurrency.Normalize(charge.Currency), -gross, day.Value, day.Value, null, day.Value,
                    charge.Description, charge.AttachmentReference)
                {
                    RuleVersion = vatPercent is { } posted ? PercentChargeRuleVersion(posted) : null,
                };
                builder.Add(source, shares[i], -split[i], context);
            }
        }

        foreach (var wire in wires)
        {
            var day = DateOnly.FromDateTime(wire.PaidAt);
            var context = await ContextAsync(orgId, wire.OwnerId, period, plan, contexts, ct);
            var source = new Source(
                OwnerLedgerEntryType.OwnerPayment, OwnerLedgerSourceType.WireBatch, wire.WireBatchId, wire.Id.ToString("N"), "wire:" + wire.Id.ToString("N"),
                wire.PropertyId, StayCurrency.Normalize(wire.Currency), -wire.Amount, day, day, day, day);
            builder.Add(source, new Share(wire.OwnerId, null, 100m), -wire.Amount, context);
        }

        if (preview is null && onlyPropertyId is null)
            await AddLateSourceIssuesAsync(orgId, period, plan, ct);
        return plan;
    }

    private async Task PlanPaymentAsync(PlanInputs inputs, PaymentSource payment, FeeBooking? feeBooking, CancellationToken ct)
    {
        var plan = inputs.Plan;
        if (payment.Gross <= 0m)
        {
            plan.Issues.Add(new OwnerReadinessIssue(OwnerReadinessCodes.SourceAmountMissing, PropertyId: payment.PropertyId, SourceId: payment.Id));
            return;
        }

        var revenueTotal = OwnerLedgerRules.RevenueOfPayment(payment.Net, payment.OwesTouristTax ? payment.TouristTax : 0m, payment.StayTotal);
        if (revenueTotal <= 0m)
            return;

        var paidOn = DateOnly.FromDateTime(payment.PaidAt);
        var shares = SharesOn(plan, inputs.Ownerships, payment.PropertyId, paidOn, payment.Id);
        if (shares is null)
            return;

        var currency = StayCurrency.Normalize(payment.Currency);
        var reference = payment.BookingId.ToString("N");
        var checkIn = DateOnly.FromDateTime(payment.CheckIn);
        var checkOut = DateOnly.FromDateTime(payment.CheckOut);
        var settled = SettleOf(inputs, payment.Stay, QuietChannelCommission(inputs, payment.Stay));
        var fraction = settled is null || payment.Stay.Gross <= 0m ? 1m : Math.Min(1m, revenueTotal / payment.Stay.Gross);
        var ownerRevenue = settled is null ? revenueTotal : Round(settled.OwnerGross * fraction);
        var revenue = Split(ownerRevenue, shares);
        var bases = settled is null ? null : Split(Round(settled.WithholdingBase * fraction), shares);
        var fee = feeBooking is not null && feeBooking.FirstPaymentId == payment.Id ? ChannelFeeOf(inputs, feeBooking.Stay) : null;
        var fees = fee is null ? null : Split(fee.Amount, shares);
        var feeType = feeBooking is null ? OwnerLedgerEntryType.ChannelFee : ChannelFeeTypeOf(inputs, feeBooking.Stay);
        var cardFee = payment.ProviderFee is > 0m ? payment.ProviderFee.Value : 0m;
        var cardFees = cardFee > 0m ? Split(cardFee, shares) : null;
        for (var i = 0; i < shares.Count; i++)
        {
            var share = shares[i];
            var context = await ContextAsync(inputs.OrgId, share.OwnerId, inputs.Period, plan, inputs.Contexts, ct);
            var recognized = context.StayRecognition && checkOut > paidOn ? checkOut : paidOn;
            if (!inputs.Period.Contains(recognized))
                continue;

            var mandate = OwnerMandateRules.InForce(inputs.Mandates, share.OwnerId, share.OwnershipId, recognized);
            var source = new Source(
                OwnerLedgerEntryType.BookingRevenue, OwnerLedgerSourceType.Payment, payment.Id, reference, "pay:" + payment.Id.ToString("N"),
                payment.PropertyId, currency, ownerRevenue, checkIn, recognized, paidOn, paidOn,
                WithholdingBase: ShareWithholdingBase(settled, fraction, bases?[i], revenue[i], shares, i, mandate,
                    revenueTotal, payment.StayGross, payment.StayCleaning));
            if (revenue[i] > 0m)
                inputs.Builder.Add(source, share, revenue[i], context);

            if (settled is not null)
            {
                var feeSource = fee is null
                    ? null
                    : source with { SourceType = OwnerLedgerSourceType.Booking, SourceId = payment.BookingId, WithholdingBase = null };
                AddSettlementLines(inputs, source, shares, i, settled, fraction, fee, feeSource, context, mandate, revenueTotal, payment.StayGross, payment.StayCleaning);
            }

            if (mandate is null)
            {
                if (settled is null)
                    plan.MandateMissing(share.OwnerId, payment.PropertyId, payment.BookingId);
            }
            else
            {
                if (settled is null)
                    AddCommission(inputs, source, shares, i, mandate, revenueTotal, payment.StayGross, payment.StayCleaning, context);

                if (mandate.PassthroughPaymentFees && cardFees is not null)
                {
                    var expense = new Source(
                        OwnerLedgerEntryType.OwnerExpense, OwnerLedgerSourceType.Payment, payment.Id, reference, "payfee:" + payment.Id.ToString("N"),
                        payment.PropertyId, StayCurrency.Normalize(payment.ProviderCurrency ?? payment.Currency), -cardFee, checkIn, recognized, paidOn, paidOn);
                    inputs.Builder.Add(WithMandate(expense, mandate), share, -cardFees[i], context);
                }
            }

            if (settled is null && fee is not null && fees is not null)
            {
                inputs.Builder.Add(
                    source with
                    {
                        Type = feeType,
                        SourceType = OwnerLedgerSourceType.Booking,
                        SourceId = payment.BookingId,
                        Group = fee.Group,
                        SourceAmount = -fee.Amount,
                        RuleVersion = fee.Source,
                    },
                    share,
                    -fees[i],
                    context);
            }
        }
    }

    /// <summary>
    /// The lines of a stay that checks out in the month. Without a collected payment (a portal, the agency's own site, a booking entered by hand) its revenue
    /// is the gross of the booking without the tourist tax (<see cref="StaySource.Gross"/>: the <see cref="Booking.BasePrice"/>, the cleaning included, of a booking
    /// priced by CasaZen; the total of the reservation less the tourist tax for a portal) recognized on the check-out (⚖ R1), with the commission of the mandate
    /// and the channel commission of a portal (<see cref="ChannelFeeTypeOf"/>: the owner's, or the agency's for information only). A price the host agreed by hand is an
    /// amount even when it is 0 (a stay for free): no revenue, nothing to tell.
    /// Every stay, whatever path posts its revenue, gets the flat fees of the mandate in force on the check-out, once (cleaning, linen: recharges of the agency); the cleaning
    /// only when the mandate recharges it at the flat rate (<see cref="CleaningRechargeMode.FlatRate"/>), because on the actual cost it comes from the cleaning requests.
    /// </summary>
    private async Task PlanStayAsync(PlanInputs inputs, StaySource stay, CancellationToken ct)
    {
        var plan = inputs.Plan;
        var reference = stay.Id.ToString("N");
        var currency = StayCurrency.Normalize(stay.Currency);
        var checkIn = DateOnly.FromDateTime(stay.CheckIn);
        var checkOut = DateOnly.FromDateTime(stay.CheckOut);
        var gross = stay.Gross;

        if (!stay.Collected && gross <= 0m && !stay.PriceOverridden)
            plan.Issues.Add(new OwnerReadinessIssue(OwnerReadinessCodes.SourceAmountMissing, PropertyId: stay.PropertyId, SourceId: stay.Id));

        if (SharesOn(plan, inputs.Ownerships, stay.PropertyId, checkOut, stay.Id) is not { } shares)
            return;

        var settled = SettleOf(inputs, stay, QuietChannelCommission(inputs, stay));
        AccumulatePercentCharges(inputs, stay, shares);

        if (!stay.Collected && gross > 0m && settled is not null)
        {
            var fee = ChannelFeeOf(inputs, stay);
            var revenue = Split(settled.OwnerGross, shares);
            var bases = Split(settled.WithholdingBase, shares);
            for (var i = 0; i < shares.Count; i++)
            {
                var share = shares[i];
                var context = await ContextAsync(inputs.OrgId, share.OwnerId, inputs.Period, plan, inputs.Contexts, ct);
                var mandate = OwnerMandateRules.InForce(inputs.Mandates, share.OwnerId, share.OwnershipId, checkOut);
                var source = new Source(
                    OwnerLedgerEntryType.BookingRevenue, OwnerLedgerSourceType.Booking, stay.Id, reference, "stay:" + reference,
                    stay.PropertyId, currency, settled.OwnerGross, checkIn, checkOut, null, checkOut,
                    WithholdingBase: ShareWithholdingBase(settled, 1m, bases[i], revenue[i], shares, i, mandate, gross, gross, stay.CleaningFee));
                if (revenue[i] > 0m)
                    inputs.Builder.Add(source, share, revenue[i], context);
                AddSettlementLines(inputs, source, shares, i, settled, 1m, fee ?? new ChannelFee(0m, ChannelFeeSources.Payload, "fee:" + reference),
                    source, context, mandate, gross, gross, stay.CleaningFee);
            }
        }
        else if (!stay.Collected && gross > 0m)
        {
            var revenue = Split(gross, shares);
            var fee = ChannelFeeOf(inputs, stay);
            var fees = fee is null ? null : Split(fee.Amount, shares);
            for (var i = 0; i < shares.Count; i++)
            {
                var share = shares[i];
                var context = await ContextAsync(inputs.OrgId, share.OwnerId, inputs.Period, plan, inputs.Contexts, ct);
                var source = new Source(
                    OwnerLedgerEntryType.BookingRevenue, OwnerLedgerSourceType.Booking, stay.Id, reference, "stay:" + reference,
                    stay.PropertyId, currency, gross, checkIn, checkOut, null, checkOut);
                inputs.Builder.Add(source, share, revenue[i], context);

                var mandate = OwnerMandateRules.InForce(inputs.Mandates, share.OwnerId, share.OwnershipId, checkOut);
                if (mandate is null)
                    plan.MandateMissing(share.OwnerId, stay.PropertyId, stay.Id);
                else
                    AddCommission(inputs, source, shares, i, mandate, gross, gross, stay.CleaningFee, context);

                if (fee is not null && fees is not null)
                {
                    inputs.Builder.Add(
                        source with { Type = ChannelFeeTypeOf(inputs, stay), Group = fee.Group, SourceAmount = -fee.Amount, RuleVersion = fee.Source },
                        share,
                        -fees[i],
                        context);
                }
            }
        }

        for (var i = 0; i < shares.Count; i++)
        {
            var share = shares[i];
            var mandate = OwnerMandateRules.InForce(inputs.Mandates, share.OwnerId, share.OwnershipId, checkOut);
            if (mandate is null)
            {
                if (settled is null)
                    plan.MandateMissing(share.OwnerId, stay.PropertyId, stay.Id);
                continue;
            }

            foreach (var (kind, rate) in new[] { (OwnerLedgerFlatFees.Cleaning, mandate.CleaningFlatRate), (OwnerLedgerFlatFees.Linen, mandate.LinenFlatRate) })
            {
                if (rate is not { } amount || amount <= 0m)
                    continue;

                if (kind == OwnerLedgerFlatFees.Cleaning && OwnerMandateRules.CleaningRechargeModeOf(mandate) == CleaningRechargeMode.ActualCost)
                    continue;

                var context = await ContextAsync(inputs.OrgId, share.OwnerId, inputs.Period, plan, inputs.Contexts, ct);
                var source = new Source(
                    OwnerLedgerEntryType.OwnerCharge, OwnerLedgerSourceType.MandateFlatFee, stay.Id, kind, "flat:" + reference + ":" + kind,
                    stay.PropertyId, context.Currency ?? currency, -amount, checkIn, checkOut, null, checkOut);
                inputs.Builder.Add(WithMandate(source, mandate), share, -Split(amount, shares)[i], context);
            }
        }
    }

    // Link the immutable mandate version as the source document, leaving the fiscal rule intact.
    // Replace the posting when the mandate changes even if the amount happens to be the same.
    private static Source WithMandate(Source source, OwnerMandate mandate) =>
        mandate.PropertyOwnershipId is null ? source : source with
        {
            Group = source.Group + ":m" + mandate.Id.ToString("N"),
            DocumentId = mandate.Id,
        };

    private static void AddCommission(
        PlanInputs inputs,
        Source source,
        IReadOnlyList<Share> shares,
        int index,
        OwnerMandate mandate,
        decimal amount,
        decimal stayGross,
        decimal stayCleaning,
        OwnerContext context)
    {
        var fee = MandateFee(shares, index, mandate, amount, stayGross, stayCleaning);
        if (fee <= 0m)
            return;
        var commission = source with { Type = OwnerLedgerEntryType.AgencyCommission, WithholdingBase = null, SourceAmount = amount };
        inputs.Builder.Add(WithMandate(commission, mandate), shares[index], -fee, context);
    }

    private static decimal MandateFee(IReadOnlyList<Share> shares, int index, OwnerMandate mandate, decimal amount, decimal stayGross, decimal stayCleaning)
    {
        var basis = OwnerLedgerRules.CommissionBaseOf(mandate.CommissionBase, amount, stayGross, stayCleaning);
        return Round(Split(basis, shares)[index] * mandate.CommissionPercent / 100m);
    }

    /// <summary>
    /// The commission a channel kept on a stay (E13/F01/US01/T02): the one of the reservation when it brought one (<c>payload</c>); otherwise, for a portal,
    /// the rule of the agency in force at the check-out (<c>channel-rule:{id}</c>) or the configured default (<c>channel-default</c>) times its base; a portal
    /// with neither is a <see cref="OwnerReadinessCodes.ChannelCommissionMissing"/> issue and no fee. <c>null</c> when there is nothing to post.
    /// </summary>
    private static ChannelFee? ChannelFeeOf(PlanInputs inputs, StaySource stay)
    {
        var reference = stay.Id.ToString("N");
        if (stay.OtaCommission is { } payload)
            return payload > 0m ? new ChannelFee(payload, ChannelFeeSources.Payload, "fee:" + reference) : null;

        if (PropertyChannelFeeOf(inputs, stay) is { } own)
            return own.Amount > 0m ? own : null;

        if (!FiscalCopy.IsOtaBookingSource(stay.Source))
            return null;

        var terms = CityTerms(inputs, stay, ChannelCommissionRules.TermsOn(inputs.ChannelRules, inputs.Defaults, stay.Source, DateOnly.FromDateTime(stay.CheckOut)));
        if (terms is null)
        {
            inputs.Plan.Issues.Add(new OwnerReadinessIssue(OwnerReadinessCodes.ChannelCommissionMissing, PropertyId: stay.PropertyId, SourceId: stay.Id));
            return null;
        }

        var gross = stay.Gross;
        var basis = OwnerLedgerRules.CommissionBaseOf(terms.Base, gross, gross, stay.CleaningFee);
        var amount = Round(basis * terms.Percent / 100m);
        var group = "fee:" + reference + (terms.RuleId is { } ruleId ? ":rule:" + ruleId.ToString("N") : ":default");
        var source = terms.RuleId is null && inputs.Settlement.Enabled && terms.Percent == OwnerSettlementRules.BookingComCityPercent && stay.Source == BookingSource.BookingCom
            ? BookingComCityDefault
            : terms.Source;
        return amount > 0m ? new ChannelFee(amount, source, group) : null;
    }

    private static OwnerLedgerEntryType ChannelFeeTypeOf(PlanInputs inputs, StaySource stay) =>
        inputs.PortalAccounts.IsAgencyAccountWithoutRecharge(stay.PropertyId, stay.Source)
            ? OwnerLedgerEntryType.ChannelFeeBorneByAgency
            : OwnerLedgerEntryType.ChannelFee;

    private async Task<HashSet<Guid>> StaysPostedFromBookingElsewhereAsync(Guid orgId, Period period, List<Guid> bookingIds, CancellationToken ct)
    {
        if (bookingIds.Count == 0)
            return [];

        var lines = await db.OwnerLedgerEntries.AsNoTracking()
            .Where(e => e.OrgId == orgId && e.SourceType == OwnerLedgerSourceType.Booking && e.EntryType == OwnerLedgerEntryType.BookingRevenue
                && e.ReversesEntryId == null && e.SourceId != null && bookingIds.Contains(e.SourceId.Value)
                && (e.PeriodYear != period.Year || e.PeriodMonth != period.Month))
            .Select(e => new { e.Id, BookingId = e.SourceId!.Value })
            .ToListAsync(ct);
        var reversed = await ReversedIdsAsync(orgId, lines.Select(e => e.Id).ToList(), ct);
        return lines.Where(e => !reversed.Contains(e.Id)).Select(e => e.BookingId).ToHashSet();
    }

    /// <summary>
    /// A closed month of an owner is never posted again, but a source that arrives or changes after the close must not vanish: the lines the sources say
    /// the month should hold, and the ledger does not hold, are a <see cref="OwnerReadinessCodes.LateSourceAfterClose"/> issue (not blocking: the close
    /// stays; a correction in a later month fixes the owner's account).
    /// </summary>
    private async Task AddLateSourceIssuesAsync(Guid orgId, Period period, Plan plan, CancellationToken ct)
    {
        if (plan.ClosedOwners.Count == 0)
            return;

        var liveKeys = (await LiveEntriesAsync(orgId, period, ct))
            .Where(e => plan.ClosedOwners.Contains(e.PropertyOwnerId))
            .Select(e => BaseKey(e.IdempotencyKey))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var late in plan.Entries.Where(e => plan.ClosedOwners.Contains(e.PropertyOwnerId) && !liveKeys.Contains(e.IdempotencyKey)))
            plan.Issues.Add(new OwnerReadinessIssue(OwnerReadinessCodes.LateSourceAfterClose, late.PropertyOwnerId, late.PropertyId, late.SourceId, Blocking: false));
    }

    private async Task<HashSet<(Guid, int, int)>> PayoutSettledMonthsAsync(Guid orgId, CancellationToken ct)
    {
        var rows = await db.OwnerPayouts.AsNoTracking()
            .Where(p => p.OrgId == orgId && p.Status == OwnerPayoutStatus.Confirmed)
            .Join(db.OwnerStatementVersions, p => p.OwnerStatementVersionId, v => v.Id, (p, v) => new { p.PropertyOwnerId, v.PeriodYear, v.PeriodMonth })
            .Distinct()
            .ToListAsync(ct);
        return rows.Select(r => (r.PropertyOwnerId, r.PeriodYear, r.PeriodMonth)).ToHashSet();
    }

    private async Task<OwnerContext> ContextAsync(
        Guid orgId,
        Guid ownerId,
        Period period,
        Plan plan,
        Dictionary<Guid, OwnerContext> cache,
        CancellationToken ct)
    {
        if (cache.TryGetValue(ownerId, out var known))
            return known;

        OwnerContext context;
        try
        {
            var resolution = await fiscal.ResolveAsync(orgId, ownerId, period.Last, ct);
            context = new OwnerContext(
                StayCurrency.Normalize(resolution.Profile.SettlementCurrency),
                string.Equals(resolution.Profile.RevenueRecognitionRule, StayRecognitionRule, StringComparison.OrdinalIgnoreCase),
                Truncate(resolution.Policy.RuleCode + "@" + resolution.Policy.Version, OwnerLedgerEntry.RuleVersionMaxLength));
        }
        catch (DomainRuleException e)
        {
            plan.Issues.Add(new OwnerReadinessIssue(e.Code, ownerId));
            context = new OwnerContext(null, false, null);
        }

        cache[ownerId] = context;
        return context;
    }

    private static List<Share>? SharesOn(Plan plan, IReadOnlyList<PropertyOwnership> ownerships, Guid propertyId, DateOnly day, Guid sourceId)
    {
        var active = ActiveOwnerships(ownerships, propertyId, day);
        if (active.Count == 0)
        {
            plan.Issues.Add(new OwnerReadinessIssue(OwnerReadinessCodes.OwnershipMissing, PropertyId: propertyId, SourceId: sourceId));
            return null;
        }

        if (active.Sum(o => o.SharePercent) != 100m)
        {
            plan.Issues.Add(new OwnerReadinessIssue(OwnerReadinessCodes.OwnershipShareGap, PropertyId: propertyId, SourceId: sourceId));
            return null;
        }

        return active.Select(o => new Share(o.PropertyOwnerId, o.Id, o.SharePercent)).ToList();
    }

    private static List<PropertyOwnership> ActiveOwnerships(IReadOnlyList<PropertyOwnership> ownerships, Guid propertyId, DateOnly day) =>
        ownerships
            .Where(o => o.PropertyId == propertyId && OwnershipCalendar.Covers(o.OwnershipStart, o.OwnershipEnd, day))
            .OrderBy(o => o.PropertyOwnerId)
            .ToList();

    internal static decimal[] Split(decimal amount, IReadOnlyList<Share> shares)
    {
        var parts = new decimal[shares.Count];
        var assigned = 0m;
        for (var i = 0; i < shares.Count - 1; i++)
        {
            parts[i] = Round(amount * shares[i].Percent / 100m);
            assigned += parts[i];
        }

        parts[^1] = amount - assigned;
        return parts;
    }

    private static DateOnly? OccurrenceIn(OwnerCharge charge, Period period)
    {
        if (charge.Recurrence == OwnerChargeRecurrence.OneTime)
            return period.Contains(charge.EffectiveFrom) ? charge.EffectiveFrom : null;
        var day = charge.EffectiveFrom > period.First ? charge.EffectiveFrom : period.First;
        return day <= period.Last && (charge.EffectiveTo is null || day <= charge.EffectiveTo) ? day : null;
    }

    internal static FxQuote? RateFor(IReadOnlyList<OwnerFxRate> rates, string from, string to, DateOnly day)
    {
        if (string.Equals(from, to, StringComparison.Ordinal))
            return new FxQuote(1m, null, null);
        var oldest = day.AddDays(-FxMaxAgeDays);
        var direct = rates
            .Where(r => r.BaseCurrency == from && r.QuoteCurrency == to && r.RateDate <= day && r.RateDate >= oldest)
            .MaxBy(r => r.RateDate);
        if (direct is not null)
            return new FxQuote(direct.Rate, direct.Source, direct.RateDate);
        var inverse = rates
            .Where(r => r.BaseCurrency == to && r.QuoteCurrency == from && r.RateDate <= day && r.RateDate >= oldest)
            .MaxBy(r => r.RateDate);
        return inverse is null ? null : new FxQuote(Math.Round(1m / inverse.Rate, 8, MidpointRounding.ToEven), inverse.Source, inverse.RateDate);
    }

    private sealed class Plan
    {
        public List<OwnerLedgerEntry> Entries { get; } = [];

        public List<OwnerReadinessIssue> Issues { get; } = [];

        public HashSet<Guid> ClosedOwners { get; } = [];

        public Dictionary<Guid, HashSet<Guid>> OwnerProperties { get; } = [];

        public IEnumerable<OwnerLedgerEntry> OpenEntries => Entries.Where(e => !ClosedOwners.Contains(e.PropertyOwnerId));

        /// <summary>
        /// The cleanings recharged at their cost (E14/F01/US02/T01) that the plan holds for an owner whose month is open, with whether the cost source says their VAT: the facts the
        /// posting raises and closes the «Da fare» from.
        /// </summary>
        public List<CleaningFact> Cleanings { get; } = [];

        public bool InterventionsPlanned { get; set; }

        private HashSet<(Guid Owner, Guid Stay)> MissingMandates { get; } = [];

        /// <summary>
        /// A stay of an owner with no mandate in force on its day (E13/F01/US01/T02): one blocking <see cref="OwnerReadinessCodes.MandateMissingForStay"/> per
        /// owner and stay, instead of a commission of zero.
        /// </summary>
        public void MandateMissing(Guid ownerId, Guid propertyId, Guid stayId)
        {
            if (MissingMandates.Add((ownerId, stayId)))
                Issues.Add(new OwnerReadinessIssue(OwnerReadinessCodes.MandateMissingForStay, ownerId, propertyId, stayId));
        }
    }

    private sealed class PlanBuilder(Guid orgId, Plan plan, IReadOnlyList<OwnerFxRate> rates, Period period)
    {
        public void Add(Source source, Share share, decimal original, OwnerContext context)
        {
            var statementCurrency = context.Currency ?? source.Currency;
            var fx = RateFor(rates, source.Currency, statementCurrency, source.FxDay);
            if (fx is null)
            {
                plan.Issues.Add(new OwnerReadinessIssue(OwnerReadinessCodes.FxMissing, share.OwnerId, source.PropertyId, source.SourceId));
                return;
            }

            var amount = Round(original * fx.Multiplier);
            plan.Entries.Add(new OwnerLedgerEntry
            {
                OrgId = orgId,
                PropertyOwnerId = share.OwnerId,
                PropertyId = source.PropertyId,
                EntryType = source.Type,
                SourceType = source.SourceType,
                SourceId = source.SourceId,
                SourceReference = source.Reference,
                SourceDocumentId = source.DocumentId,
                AttachmentReference = source.Attachment,
                IdempotencyKey = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{source.Group}:{(int)source.Type}:{share.OwnerId:N}:{Cents(original)}:{statementCurrency}:{Cents(amount)}{(context.RuleVersion is null ? NoRuleKeySuffix : string.Empty)}{(source.WithholdingBase is { } wb ? ":wb" + Cents(wb).ToString(CultureInfo.InvariantCulture) : string.Empty)}"),
                ServiceDate = source.ServiceDate,
                RecognitionDate = source.RecognitionDate,
                PaymentDate = source.PaymentDate,
                PeriodYear = period.Year,
                PeriodMonth = period.Month,
                PropertyOwnershipId = share.OwnershipId,
                SharePercent = share.Percent,
                OriginalCurrency = source.Currency,
                SourceAmount = source.SourceAmount,
                OriginalAmount = original,
                StatementCurrency = statementCurrency,
                FxRate = fx.Multiplier,
                FxSource = fx.Source,
                FxDate = fx.Day,

                RuleVersion = source.RuleVersion ?? context.RuleVersion,
                Amount = amount,
                WithholdingBaseOriginalAmount = source.WithholdingBase,
                Description = Truncate(source.Description, OwnerLedgerEntry.TextMaxLength),
            });
        }

        private static long Cents(decimal value) => decimal.ToInt64(Math.Round(value * 100m, 0, MidpointRounding.ToEven));
    }

    internal sealed record Share(Guid OwnerId, Guid? OwnershipId, decimal Percent);

    internal sealed record FxQuote(decimal Multiplier, string? Source, DateOnly? Day);

    private sealed record OwnerContext(string? Currency, bool StayRecognition, string? RuleVersion);

    private sealed record Source(
        OwnerLedgerEntryType Type,
        OwnerLedgerSourceType SourceType,
        Guid SourceId,
        string? Reference,
        string Group,
        Guid? PropertyId,
        string Currency,
        decimal SourceAmount,
        DateOnly ServiceDate,
        DateOnly RecognitionDate,
        DateOnly? PaymentDate,
        DateOnly FxDay,
        string? Description = null,
        string? Attachment = null,
        string? RuleVersion = null,
        decimal? WithholdingBase = null,
        Guid? DocumentId = null);

    private sealed record PaymentSource(
        Guid Id,
        Guid BookingId,
        Guid PropertyId,
        decimal Gross,
        decimal Net,
        DateTime PaidAt,
        DateTime CheckIn,
        DateTime CheckOut,
        string? Currency,
        decimal TouristTax,
        decimal StayTotal,
        decimal StayGross,
        decimal StayCleaning,
        decimal? ProviderFee,
        string? ProviderCurrency,
        BookingStatus Status,
        DateTime? NoShowAt,
        StaySource Stay)
    {
        public bool OwesTouristTax => AlloggiatiStatusRules.ActiveBookingStatuses.Contains(Status) && NoShowAt is null;
    }

    private sealed record StaySource(
        Guid Id,
        Guid PropertyId,
        BookingSource Source,
        decimal BasePrice,
        decimal CleaningFee,
        decimal? OtaCommission,
        DateTime CheckIn,
        DateTime CheckOut,
        string? Currency,
        bool Collected,
        decimal TotalPrice,
        decimal TouristTax,
        bool PriceOverridden,
        string? ChannelLabel,
        DateTime BookedAt,
        int Guests,
        string? City,
        string? Country)
    {
        public decimal Gross => OwnerLedgerRules.GrossOfStay(FiscalCopy.IsOtaBookingSource(Source), BasePrice, TotalPrice, TouristTax);

        public SettlementChannel Channel => SettlementChannels.Of(Source, ChannelLabel);

        public SettlementStay ToSettlement(decimal channelCommission) => new(
            Channel, DateOnly.FromDateTime(CheckIn), DateOnly.FromDateTime(CheckOut), DateOnly.FromDateTime(BookedAt), Guests, Gross, CleaningFee, channelCommission);
    }

    private sealed record FeeBooking(StaySource Stay, Guid FirstPaymentId);

    private sealed record ChannelFee(decimal Amount, string Source, string Group);

    private sealed record PlanInputs(
        Guid OrgId,
        Period Period,
        Plan Plan,
        PlanBuilder Builder,
        Dictionary<Guid, OwnerContext> Contexts,
        IReadOnlyList<PropertyOwnership> Ownerships,
        IReadOnlyList<OwnerMandate> Mandates,
        IReadOnlyList<OrgChannelCommissionRule> ChannelRules,
        OwnerAccountingOptions Defaults,
        PortalAccountHolders PortalAccounts,
        SettlementConfig Settlement)
    {
        public Dictionary<(Guid ChargeId, Guid OwnerId, Guid? OwnershipId), PercentChargeAccumulator> PercentCharges { get; } = [];
    }

    private sealed record WireSource(
        Guid Id,
        Guid WireBatchId,
        DateTime PaidAt,
        string? Currency,
        Guid OwnerId,
        Guid PropertyId,
        decimal Amount,
        int StatementYear,
        int StatementMonth);
}
