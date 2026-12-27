using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Enums;
using Casazen.Core.Users.Contracts;

namespace Casazen.Web.Pricing.DTOs;

public sealed record RevenueHouseDto(
    Guid PropertyId, string Name, string? Code, decimal NightlyRate, string Currency, decimal? PriceFloor, decimal? PriceCeiling);

public sealed record RevenuePeriodDto(Guid Id, string Name, DateOnly From, DateOnly To, string Demand, IReadOnlyList<Guid>? PropertyIds);

public sealed record RevenueStrategyDto(
    string Priority,
    int? TargetOccupancyPercent,
    int? LastMinuteDays,
    int? MaxDropPercent,
    int? MaxRaisePercent,
    int? MinNightsAtLeast,
    int? MinNightsAtMost,
    DateTime? UpdatedAt,
    UserReference? UpdatedBy,
    IReadOnlyList<RevenueHouseDto> Houses,
    IReadOnlyList<RevenuePeriodDto> Periods)
{
    public static RevenueStrategyDto From(RevenueStrategyView strategy, UserReference? updatedBy) => new(
        NameOf(strategy.Values.Priority),
        strategy.Values.TargetOccupancyPercent,
        strategy.Values.LastMinuteDays,
        strategy.Values.MaxDropPercent,
        strategy.Values.MaxRaisePercent,
        strategy.Values.MinNightsAtLeast,
        strategy.Values.MinNightsAtMost,
        strategy.UpdatedAt,
        updatedBy,
        [.. strategy.Houses.Select(h => new RevenueHouseDto(h.PropertyId, h.Name, h.Code, h.NightlyRate, h.Currency, h.PriceFloor, h.PriceCeiling))],
        [.. strategy.Periods.Select(p => new RevenuePeriodDto(p.Id, p.Name, p.From, p.To, NameOf(p.Demand), p.PropertyIds))]);

    private static string NameOf<TEnum>(TEnum value) where TEnum : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
}

public sealed class RevenueStrategyRequest
{
    [Required(ErrorMessage = "RevenueFieldRequired")]
    public RevenuePriority? Priority { get; set; }

    public int? TargetOccupancyPercent { get; set; }

    public int? LastMinuteDays { get; set; }

    public int? MaxDropPercent { get; set; }

    public int? MaxRaisePercent { get; set; }

    public int? MinNightsAtLeast { get; set; }

    public int? MinNightsAtMost { get; set; }

    public List<RevenueHouseLimitRequest?>? Houses { get; set; }

    public RevenueStrategyValues ToValues() =>
        new(Priority!.Value, TargetOccupancyPercent, LastMinuteDays, MaxDropPercent, MaxRaisePercent, MinNightsAtLeast, MinNightsAtMost);

    public IReadOnlyList<RevenueHouseLimit> ToHouses() =>
        [.. (Houses ?? []).OfType<RevenueHouseLimitRequest>().Select(h => new RevenueHouseLimit(h.PropertyId, h.PriceFloor, h.PriceCeiling))];
}

public sealed class RevenueHouseLimitRequest
{
    public Guid PropertyId { get; set; }

    public decimal? PriceFloor { get; set; }

    public decimal? PriceCeiling { get; set; }
}

public sealed class RevenuePeriodRequest
{
    public string? Name { get; set; }

    [Required(ErrorMessage = "RevenueFieldRequired")]
    public DateOnly? From { get; set; }

    [Required(ErrorMessage = "RevenueFieldRequired")]
    public DateOnly? To { get; set; }

    [Required(ErrorMessage = "RevenueFieldRequired")]
    public RevenueDemand? Demand { get; set; }

    public List<Guid>? PropertyIds { get; set; }

    public RevenuePeriodInput ToInput() => new(Name, From!.Value, To!.Value, Demand!.Value, PropertyIds);
}
