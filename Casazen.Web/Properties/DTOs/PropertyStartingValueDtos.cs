using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Users.Contracts;

namespace Casazen.Web.Properties.DTOs;

public sealed record PropertyStartingValuesDto(
    TimeOnly? CheckInFrom,
    TimeOnly? CheckOutBy,
    TimeOnly? LateArrivalUntil,
    decimal? DamageDeposit,
    decimal? CleaningFee,
    Guid? CancellationPolicyId,
    int? MinNights,
    decimal? WeekendSurchargePercent,
    decimal? WeeklyDiscountPercent,
    decimal? MonthlyDiscountPercent,
    decimal? PetFee,
    decimal? ExtraGuestFeePerNight,
    DateTime? UpdatedAt,
    UserReference? UpdatedBy)
{
    public static PropertyStartingValuesDto From(PropertyStartingValues values, UserReference? updatedBy) => new(
        values.CheckInFrom,
        values.CheckOutBy,
        values.LateArrivalUntil,
        values.DamageDeposit,
        values.CleaningFee,
        values.CancellationPolicyId,
        values.MinNights,
        values.WeekendSurchargePercent,
        values.WeeklyDiscountPercent,
        values.MonthlyDiscountPercent,
        values.PetFee,
        values.ExtraGuestFeePerNight,
        values.UpdatedAt,
        updatedBy);
}

public sealed class PropertyStartingSheetRequest
{
    public TimeOnly? CheckInFrom { get; set; }

    public TimeOnly? CheckOutBy { get; set; }

    public TimeOnly? LateArrivalUntil { get; set; }

    [Range(0, 50000, ErrorMessage = "PropertyDamageDepositRange")]
    public decimal? DamageDeposit { get; set; }

    [Range(0, 10000, ErrorMessage = "PropertyCleaningFeeRange")]
    public decimal? CleaningFee { get; set; }

    public Guid? CancellationPolicyId { get; set; }

    public PropertyStartingSheet ToSheet() => new(CheckInFrom, CheckOutBy, LateArrivalUntil, DamageDeposit, CleaningFee, CancellationPolicyId);
}

public sealed class PropertyStartingPricingRequest
{
    public int? MinNights { get; set; }

    public decimal? WeekendSurchargePercent { get; set; }

    public decimal? WeeklyDiscountPercent { get; set; }

    public decimal? MonthlyDiscountPercent { get; set; }

    [Range(0, 1000, ErrorMessage = "PropertyPetFeeRange")]
    public decimal? PetFee { get; set; }

    [Range(0, (double)PropertyHouseRules.MaxExtraGuestFeePerNight, ErrorMessage = "PropertyExtraGuestFeeRange")]
    public decimal? ExtraGuestFeePerNight { get; set; }

    public PropertyStartingPricing ToPricing() =>
        new(MinNights, WeekendSurchargePercent, WeeklyDiscountPercent, MonthlyDiscountPercent, PetFee, ExtraGuestFeePerNight);
}

public sealed class PropertyBulkSettingsRequest
{
    public List<Guid>? PropertyIds { get; set; }

    public string? Field { get; set; }

    public string? Value { get; set; }
}
