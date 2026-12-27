using Casazen.Core.Pricing.Enums;
using Casazen.Core.Pricing.Services;

namespace Casazen.Core.Pricing.Contracts;

public sealed record RevenueStrategyValues(
    RevenuePriority Priority = RevenuePriority.Balanced,
    int? TargetOccupancyPercent = null,
    int? LastMinuteDays = null,
    int? MaxDropPercent = null,
    int? MaxRaisePercent = null,
    int? MinNightsAtLeast = null,
    int? MinNightsAtMost = null);

public sealed record RevenueHouseLimit(Guid PropertyId, decimal? PriceFloor, decimal? PriceCeiling);

// No list of houses means every house. An empty one means none: the houses of the period were all deleted.
public sealed record RevenuePeriodInput(string? Name, DateOnly From, DateOnly To, RevenueDemand Demand, IReadOnlyList<Guid>? PropertyIds);

public sealed record RevenuePeriodView(Guid Id, string Name, DateOnly From, DateOnly To, RevenueDemand Demand, IReadOnlyList<Guid>? PropertyIds)
{
    public bool Covers(Guid propertyId) => PropertyIds is null || PropertyIds.Contains(propertyId);
}

public sealed record RevenueHouseView(
    Guid PropertyId, string Name, string? Code, decimal NightlyRate, string Currency, decimal? PriceFloor, decimal? PriceCeiling);

public sealed record RevenueStrategyView(
    RevenueStrategyValues Values,
    DateTime? UpdatedAt,
    string? UpdatedByUserId,
    IReadOnlyList<RevenueHouseView> Houses,
    IReadOnlyList<RevenuePeriodView> Periods);

public interface IRevenueStrategyService
{
    Task<RevenueStrategyView> GetAsync(Guid orgId, CancellationToken ct = default);

    Task<RevenueStrategyView> SaveAsync(
        Guid orgId, RevenueStrategyValues values, IReadOnlyList<RevenueHouseLimit> houses, string? actorUserId, CancellationToken ct = default);

    Task<RevenueStrategyView> AddPeriodAsync(Guid orgId, RevenuePeriodInput period, string? actorUserId, CancellationToken ct = default);

    Task<RevenueStrategyView> ChangePeriodAsync(Guid orgId, Guid periodId, RevenuePeriodInput period, string? actorUserId, CancellationToken ct = default);

    Task<RevenueStrategyView> RemovePeriodAsync(Guid orgId, Guid periodId, string? actorUserId, CancellationToken ct = default);

    Task<RevenueLimits> GetLimitsAsync(Guid orgId, CancellationToken ct = default);
}
