using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Reports;
using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Settlement;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Dashboard.Reports;

/// <summary>
/// The commission of each stay by the rules of the owners' accounting, in the same order: the one the channel reported, the one of the property, the one of
/// the agency, the default of the channel. Only the first is a fact, the others are an estimate.
/// </summary>
public sealed class ReportCommissionReader(
    AppDbContext db, IFeatureFlags flags, IOptions<OwnerAccountingOptions> options) : IReportCommissionReader
{
    public async Task<IReadOnlyDictionary<Guid, ReportStayCommission>> CommissionsAsync(
        ReportSuiteContext context, HostDashboardPeriod period, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var orgId = context.Scope.OrgId;
        var stays = await db.ReportBookings(context).ConfirmedIn(period)
            .Select(b => new
            {
                b.Id,
                b.PropertyId,
                b.Source,
                b.ChannelLabel,
                b.OtaCommission,
                b.BasePrice,
                b.TotalPrice,
                b.TouristTax,
                b.CleaningFee,
                b.CheckOutDate,
            })
            .ToListAsync(cancellationToken);
        var orgRules = await db.OrgChannelCommissionRules.AsNoTracking().Where(r => r.OrgId == orgId).ToListAsync(cancellationToken);
        var settlementRules = flags.IsEnabled(FeatureFlags.OwnerSettlementRules);
        var propertyRules = settlementRules
            ? (await db.PropertyChannelCommissions.AsNoTracking().Where(r => r.OrgId == orgId).ToListAsync(cancellationToken)).ToLookup(r => r.PropertyId)
            : null;
        var properties = context.Properties.ToDictionary(p => p.Id);

        ReportStayCommission Estimate(Guid propertyId, BookingSource source, string? label, decimal gross, decimal cleaning, DateOnly checkOut)
        {
            var own = propertyRules?[propertyId]
                .Where(r => r.Channel == SettlementChannels.Of(source, label) && r.ValidFrom <= checkOut && (r.ValidTo is not { } last || last >= checkOut))
                .MaxBy(r => r.ValidFrom);
            if (own is not null)
                return new ReportStayCommission(StayNights.Money(gross * own.Percent / 100m), true);
            if (!FiscalCopy.IsOtaBookingSource(source))
                return new ReportStayCommission(0m, false);
            if (ChannelCommissionRules.TermsOn(orgRules, options.Value, source, checkOut) is not { } terms)
                return new ReportStayCommission(null, false);

            var percent = terms.Percent;
            if (settlementRules && terms.RuleId is null && source == BookingSource.BookingCom && properties.GetValueOrDefault(propertyId) is { } property
                && OwnerSettlementRules.IsBookingComEighteenPercentCity(property.City, property.Country))
            {
                percent = Math.Max(percent, OwnerSettlementRules.BookingComCityPercent);
            }

            return new ReportStayCommission(StayNights.Money(OwnerLedgerRules.CommissionBaseOf(terms.Base, gross, gross, cleaning) * percent / 100m), true);
        }

        return stays.ToDictionary(stay => stay.Id, stay =>
        {
            if (stay.OtaCommission is { } reported)
                return new ReportStayCommission(Math.Max(0m, reported), false);
            var gross = OwnerLedgerRules.GrossOfStay(FiscalCopy.IsOtaBookingSource(stay.Source), stay.BasePrice, stay.TotalPrice, stay.TouristTax);
            // Nothing can be estimated on a price nobody told.
            if (gross <= 0m && FiscalCopy.IsOtaBookingSource(stay.Source))
                return new ReportStayCommission(null, false);
            return Estimate(stay.PropertyId, stay.Source, stay.ChannelLabel, gross, stay.CleaningFee, DateOnly.FromDateTime(stay.CheckOutDate));
        });
    }
}
