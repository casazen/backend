using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.OrgTeam;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Pricing.Entities;
using Casazen.Core.Pricing.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Pricing.Services;

public sealed class RevenueStrategyService(AppDbContext db, IFeatureFlags flags, TimeProvider clock, IActivityLog activityLog) : IRevenueStrategyService
{
    public async Task<RevenueStrategyView> GetAsync(Guid orgId, CancellationToken ct = default)
    {
        var stored = await db.OrgRevenueStrategies.AsNoTracking().FirstOrDefaultAsync(s => s.OrgId == orgId, ct);
        var houses = await HousesOf(orgId)
            .OrderBy(p => p.Name).ThenBy(p => p.Id)
            .Select(p => new { p.Id, p.Name, p.ShortCode, p.NightlyRate, p.Currency, Limit = db.PropertyRevenueLimits.FirstOrDefault(l => l.PropertyId == p.Id) })
            .ToListAsync(ct);
        var periods = await PeriodsAsync(orgId, ct);

        return new RevenueStrategyView(
            stored is null ? new RevenueStrategyValues() : ValuesOf(stored),
            stored?.UpdatedAt,
            stored?.UpdatedByUserId,
            [.. houses.Select(p => new RevenueHouseView(p.Id, p.Name, p.ShortCode, p.NightlyRate, p.Currency, p.Limit?.PriceFloor, p.Limit?.PriceCeiling))],
            // An archived house, or one let by the month, is not in the list of the page: a period never names a house the page cannot show.
            periods.ConvertAll(period => period.PropertyIds is null
                ? period
                : period with { PropertyIds = [.. houses.Select(p => p.Id).Where(period.PropertyIds.Contains)] }));
    }

    public async Task<RevenueLimits> GetLimitsAsync(Guid orgId, CancellationToken ct = default)
    {
        if (!flags.IsEnabled(FeatureFlags.RevenueStrategy))
            return RevenueLimits.None;

        var stored = await db.OrgRevenueStrategies.AsNoTracking()
            .Where(s => s.OrgId == orgId)
            .Select(s => new { Strategy = s, Limits = db.PropertyRevenueLimits.Where(l => l.OrgId == s.OrgId).ToList() })
            .FirstOrDefaultAsync(ct);
        return stored is null
            ? RevenueLimits.None
            : new RevenueLimits(
                ValuesOf(stored.Strategy),
                stored.Limits.Select(l => new RevenueHouseLimit(l.PropertyId, l.PriceFloor, l.PriceCeiling)),
                await PeriodsAsync(orgId, ct));
    }

    public Task<RevenueStrategyView> SaveAsync(
        Guid orgId, RevenueStrategyValues values, IReadOnlyList<RevenueHouseLimit> houses, string? actorUserId, CancellationToken ct = default)
    {
        RevenueStrategyRules.EnsureValues(values);
        ArgumentNullException.ThrowIfNull(houses);
        var limits = houses.Select(RevenueStrategyRules.Normalize).ToList();
        return WriteAsync(orgId, actorUserId, async (strategy, _) =>
        {
            strategy.Priority = values.Priority;
            strategy.TargetOccupancyPercent = values.TargetOccupancyPercent;
            strategy.LastMinuteDays = values.LastMinuteDays;
            strategy.MaxDropPercent = values.MaxDropPercent;
            strategy.MaxRaisePercent = values.MaxRaisePercent;
            strategy.MinNightsAtLeast = values.MinNightsAtLeast;
            strategy.MinNightsAtMost = values.MinNightsAtMost;
            await WriteLimitsAsync(orgId, limits, ct);
        }, ct);
    }

    public Task<RevenueStrategyView> AddPeriodAsync(Guid orgId, RevenuePeriodInput period, string? actorUserId, CancellationToken ct = default)
    {
        var input = RevenueStrategyRules.Normalize(period);
        return WriteAsync(orgId, actorUserId, async (_, now) =>
        {
            RevenueStrategyRules.EnsureRoomForPeriod(await db.RevenuePeriods.CountAsync(p => p.OrgId == orgId, ct));
            var added = new RevenuePeriod { OrgId = orgId, CreatedAt = now };
            await FillAsync(added, input, now, ct);
            db.RevenuePeriods.Add(added);
        }, ct);
    }

    public Task<RevenueStrategyView> ChangePeriodAsync(Guid orgId, Guid periodId, RevenuePeriodInput period, string? actorUserId, CancellationToken ct = default)
    {
        var input = RevenueStrategyRules.Normalize(period);
        return WriteAsync(orgId, actorUserId, async (_, now) => await FillAsync(await RequirePeriodAsync(orgId, periodId, ct), input, now, ct), ct);
    }

    public Task<RevenueStrategyView> RemovePeriodAsync(Guid orgId, Guid periodId, string? actorUserId, CancellationToken ct = default) =>
        WriteAsync(orgId, actorUserId, async (_, _) => db.RevenuePeriods.Remove(await RequirePeriodAsync(orgId, periodId, ct)), ct);

    private async Task<RevenueStrategyView> WriteAsync(Guid orgId, string? actorUserId, Func<OrgRevenueStrategy, DateTime, Task> change, CancellationToken ct)
    {
        // Two first saves made together would insert the row of the organization twice, and two new periods would both be the last one allowed.
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, ct, (PostgresAdvisoryLocks.Scope.OrgRevenueStrategy, orgId.ToString("N")));
        var strategy = await db.OrgRevenueStrategies.FirstOrDefaultAsync(s => s.OrgId == orgId, ct);
        if (strategy is null)
        {
            strategy = new OrgRevenueStrategy { OrgId = orgId };
            db.OrgRevenueStrategies.Add(strategy);
        }

        var now = UtcDateTime.TruncateToMicroseconds(clock.GetUtcNow().UtcDateTime);
        await change(strategy, now);
        strategy.UpdatedAt = now;
        strategy.UpdatedByUserId = actorUserId;
        activityLog.Record(OrgActivity.Of(orgId, OrgActivityType.OrgSettingsChanged, actorUserId, orgId.ToString()));
        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return await GetAsync(orgId, ct);
    }

    private async Task WriteLimitsAsync(Guid orgId, List<RevenueHouseLimit> limits, CancellationToken ct)
    {
        var ids = limits.Select(limit => limit.PropertyId).Distinct().ToList();
        await EnsureHousesAsync(orgId, ids, ct);
        var stored = await db.PropertyRevenueLimits.Where(l => l.OrgId == orgId && ids.Contains(l.PropertyId)).ToDictionaryAsync(l => l.PropertyId, ct);

        // A house written twice keeps its last row, as it would with two saves.
        foreach (var limit in limits.GroupBy(limit => limit.PropertyId).Select(rows => rows.Last()))
        {
            var row = stored.GetValueOrDefault(limit.PropertyId);
            if (limit is { PriceFloor: null, PriceCeiling: null })
            {
                if (row is not null)
                    db.PropertyRevenueLimits.Remove(row);
                continue;
            }

            if (row is null)
            {
                row = new PropertyRevenueLimit { OrgId = orgId, PropertyId = limit.PropertyId };
                db.PropertyRevenueLimits.Add(row);
            }

            row.PriceFloor = limit.PriceFloor;
            row.PriceCeiling = limit.PriceCeiling;
        }
    }

    private async Task FillAsync(RevenuePeriod period, RevenuePeriodInput input, DateTime now, CancellationToken ct)
    {
        var houses = input.PropertyIds ?? [];
        await EnsureHousesAsync(period.OrgId, houses, ct);

        period.Name = input.Name!;
        period.FromDate = input.From;
        period.ToDate = input.To;
        period.Demand = input.Demand;
        period.AllProperties = input.PropertyIds is null;
        period.UpdatedAt = now;
        // The page never shows an archived house, so its absence from the list is not a choice: the period covers it again when it comes back.
        var linked = period.Properties.Select(link => link.PropertyId).ToList();
        var shown = input.PropertyIds is null ? linked : await HousesOf(period.OrgId).Where(p => linked.Contains(p.Id)).Select(p => p.Id).ToListAsync(ct);
        foreach (var link in period.Properties.Where(link => shown.Contains(link.PropertyId) && !houses.Contains(link.PropertyId)).ToList())
            period.Properties.Remove(link);
        foreach (var propertyId in houses.Except(period.Properties.Select(link => link.PropertyId)).ToList())
            period.Properties.Add(new RevenuePeriodProperty { OrgId = period.OrgId, PropertyId = propertyId });
    }

    private async Task<RevenuePeriod> RequirePeriodAsync(Guid orgId, Guid periodId, CancellationToken ct) =>
        await db.RevenuePeriods.Include(p => p.Properties).FirstOrDefaultAsync(p => p.OrgId == orgId && p.Id == periodId, ct)
        ?? throw new NotFoundException($"Revenue period {periodId} not found") { Code = RevenueStrategyErrors.PeriodNotFound, MessageKey = "RevenuePeriodNotFound" };

    // One house out of reach answers for the whole request as if none existed.
    private async Task EnsureHousesAsync(Guid orgId, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count > 0 && await HousesOf(orgId).CountAsync(p => ids.Contains(p.Id), ct) != ids.Count)
            throw new NotFoundException("Property not found") { Code = ManualBlockErrorCodes.PropertyNotFound, MessageKey = ManualBlockErrorCodes.PropertyNotFoundMessageKey };
    }

    // The houses of the operational list, archived ones left out: a house published through the channel manager is there even while it is not active.
    private IQueryable<Property> HousesOf(Guid orgId) => db.Properties.AsNoTracking()
        .Where(p => p.OrgId == orgId && p.ArchivedAt == null
            && (p.IsActive || db.OctorateListingMappings.Any(m => m.OrgId == p.OrgId && m.PropertyId == p.Id && m.Status == OctorateMappingStatus.Confirmed)))
        .Where(PropertyRentalModeRules.IsShortRent);

    private Task<List<RevenuePeriodView>> PeriodsAsync(Guid orgId, CancellationToken ct) => db.RevenuePeriods.AsNoTracking()
        .Where(p => p.OrgId == orgId)
        .OrderBy(p => p.FromDate).ThenBy(p => p.Name).ThenBy(p => p.Id)
        .Select(p => new RevenuePeriodView(p.Id, p.Name, p.FromDate, p.ToDate, p.Demand, p.AllProperties ? null : p.Properties.Select(link => link.PropertyId).ToList()))
        .ToListAsync(ct);

    private static RevenueStrategyValues ValuesOf(OrgRevenueStrategy stored) => new(
        stored.Priority,
        stored.TargetOccupancyPercent,
        stored.LastMinuteDays,
        stored.MaxDropPercent,
        stored.MaxRaisePercent,
        stored.MinNightsAtLeast,
        stored.MinNightsAtMost);
}
