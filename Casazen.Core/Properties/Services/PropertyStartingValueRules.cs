using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Services;

namespace Casazen.Core.Properties.Services;

public static class PropertyStartingValueRules
{
    public const int WeeklyNights = 7;

    public const int MonthlyNights = 28;

    public static IReadOnlyList<StayDiscountTier> DiscountsOf(decimal? weekly, decimal? monthly)
    {
        var tiers = new List<StayDiscountTier>(2);
        if (weekly is { } week)
            tiers.Add(new StayDiscountTier(WeeklyNights, week));
        if (monthly is { } month)
            tiers.Add(new StayDiscountTier(MonthlyNights, month));
        return StayDiscountRules.Normalize(tiers);
    }

    public static IReadOnlyList<StayDiscountTier> Apply(Property property, PropertyCreationInput input, PropertyStartingValues values)
    {
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(values);

        // Stay times, fees and discounts have no meaning for a house let by the month or the year.
        if (property.RentalMode == RentalMode.Long)
            return [];

        // A time the host wrote may leave no room for the agency's one: the host's window wins and the agency's time is left out.
        if (property.CheckInFrom is null && (property.CheckInTo is not { } latest || values.CheckInFrom is not { } earliest || earliest < latest))
            property.CheckInFrom = values.CheckInFrom;
        property.CheckOutBy ??= values.CheckOutBy;
        property.MinNights ??= values.MinNights;
        if (!input.WeekendSurchargeSent)
            property.WeekendSurchargePercent = values.WeekendSurchargePercent ?? property.WeekendSurchargePercent;
        if (!HasOwnCancellationTerms(property))
            property.CancellationPolicyId = values.CancellationPolicyId;

        // The amounts of the agency are in euro: written as they are on a house in francs they would be another price.
        if (!SwissPlace.IsSwissCountry(property.Country))
        {
            if (!input.DamageDepositSent)
                property.DamageDeposit = values.DamageDeposit ?? property.DamageDeposit;
            if (!input.CleaningFeeSent)
                property.CleaningFee = values.CleaningFee ?? property.CleaningFee;
            if (property.PetFee is null && values.PetFee is { } petFee)
            {
                property.PetFee = petFee;
                property.PetFeeUnit = PetFeeUnit.PerStay;
            }

            property.ExtraGuestFeePerNight ??= values.ExtraGuestFeePerNight;
        }

        return DiscountsOf(values.WeeklyDiscountPercent, values.MonthlyDiscountPercent);
    }

    public static decimal? ToCents(decimal? amount) =>
        amount is { } value ? Math.Round(value, 2, MidpointRounding.AwayFromZero) : null;

    public static void EnsurePricing(PropertyStartingPricing pricing)
    {
        ArgumentNullException.ThrowIfNull(pricing);
        if (!PropertyStayRules.IsValidMinNights(pricing.MinNights))
            throw new DomainRuleException(PropertyStayRules.MinNightsInvalidCode, "PropertyMinNightsInvalid");
        if (pricing.WeekendSurchargePercent is { } weekend && !PropertyStayRules.IsValidWeekendSurcharge(weekend))
            throw new DomainRuleException(PropertyStayRules.WeekendSurchargeInvalidCode, "PropertyWeekendSurchargeInvalid");
        DiscountsOf(pricing.WeeklyDiscountPercent, pricing.MonthlyDiscountPercent);
    }

    private static bool HasOwnCancellationTerms(Property property) =>
        property.CancellationPolicyId is not null
        || property.CancellationFullRefundHours is not null
        || property.CancellationPartialRefundHours is not null
        || property.CancellationPartialRefundPercent is not null;
}
