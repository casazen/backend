using Casazen.Core.Entities;
using Casazen.Core.Services;

namespace Casazen.Core.Properties.Contracts;

public sealed record PropertyStartingValues
{
    public static PropertyStartingValues None { get; } = new();

    public TimeOnly? CheckInFrom { get; init; }

    public TimeOnly? CheckOutBy { get; init; }

    public TimeOnly? LateArrivalUntil { get; init; }

    public decimal? DamageDeposit { get; init; }

    public decimal? CleaningFee { get; init; }

    public Guid? CancellationPolicyId { get; init; }

    public int? MinNights { get; init; }

    public decimal? WeekendSurchargePercent { get; init; }

    public decimal? WeeklyDiscountPercent { get; init; }

    public decimal? MonthlyDiscountPercent { get; init; }

    public decimal? PetFee { get; init; }

    public decimal? ExtraGuestFeePerNight { get; init; }

    public DateTime? UpdatedAt { get; init; }

    public string? UpdatedByUserId { get; init; }
}

public sealed record PropertyStartingSheet(
    TimeOnly? CheckInFrom,
    TimeOnly? CheckOutBy,
    TimeOnly? LateArrivalUntil,
    decimal? DamageDeposit,
    decimal? CleaningFee,
    Guid? CancellationPolicyId);

public sealed record PropertyStartingPricing(
    int? MinNights,
    decimal? WeekendSurchargePercent,
    decimal? WeeklyDiscountPercent,
    decimal? MonthlyDiscountPercent,
    decimal? PetFee,
    decimal? ExtraGuestFeePerNight);

// The amounts of the property that cannot be null say here whether the request carried them: a zero the host wrote is a value, a missing field is not.
public sealed record PropertyCreationInput(bool WeekendSurchargeSent, bool CleaningFeeSent, bool DamageDepositSent);

public interface IPropertyStartingValuesService
{
    Task<PropertyStartingValues> GetAsync(Guid orgId, CancellationToken ct = default);

    Task<PropertyStartingValues> SaveSheetAsync(Guid orgId, PropertyStartingSheet sheet, string? actorUserId, CancellationToken ct = default);

    Task<PropertyStartingValues> SavePricingAsync(Guid orgId, PropertyStartingPricing pricing, string? actorUserId, CancellationToken ct = default);

    Task<IReadOnlyList<StayDiscountTier>> ApplyToNewAsync(Property property, PropertyCreationInput input, CancellationToken ct = default);
}
