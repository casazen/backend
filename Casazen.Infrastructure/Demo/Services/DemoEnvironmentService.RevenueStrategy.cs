using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.Pricing.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public partial class DemoEnvironmentService
{
    private static readonly string[] RevenueMarkers = [TestDataEntities.OrgRevenueStrategy, TestDataEntities.PropertyRevenueLimit, TestDataEntities.RevenuePeriod];

    internal async Task SeedRevenueStrategyAsync(Guid orgId, string ownerId, CancellationToken cancellationToken)
    {
        var template = DemoShowcaseCatalog.RevenueStrategyExample;
        if (await db.OrgRevenueStrategies.IgnoreQueryFilters([Tenant]).AnyAsync(s => s.OrgId == orgId, cancellationToken))
        {
            logger.LogInformation("Demo revenue strategy skipped: org {OrgId} already has one of its own", orgId);
            return;
        }

        var houses = await Markers()
            .Where(m => m.OrgId == orgId && m.Origin == TestDataOrigins.Showcase && m.EntityType == TestDataEntities.Property && m.TemplateKey != null)
            .ToDictionaryAsync(m => m.TemplateKey!, m => m.EntityId, cancellationToken);
        var now = UtcNow();
        db.OrgRevenueStrategies.Add(new OrgRevenueStrategy
        {
            OrgId = orgId,
            Priority = template.Values.Priority,
            TargetOccupancyPercent = template.Values.TargetOccupancyPercent,
            LastMinuteDays = template.Values.LastMinuteDays,
            MaxDropPercent = template.Values.MaxDropPercent,
            MaxRaisePercent = template.Values.MaxRaisePercent,
            MinNightsAtLeast = template.Values.MinNightsAtLeast,
            MinNightsAtMost = template.Values.MinNightsAtMost,
            UpdatedAt = now,
            UpdatedByUserId = ownerId,
        });
        await MarkAsync(orgId, TestDataEntities.OrgRevenueStrategy, orgId, TestDataOrigins.Showcase, template.Key, cancellationToken);

        foreach (var limit in template.Limits.Where(limit => houses.ContainsKey(limit.PropertyKey)))
        {
            var row = new PropertyRevenueLimit { OrgId = orgId, PropertyId = houses[limit.PropertyKey], PriceFloor = limit.PriceFloor, PriceCeiling = limit.PriceCeiling };
            db.PropertyRevenueLimits.Add(row);
            await MarkAsync(orgId, TestDataEntities.PropertyRevenueLimit, row.Id, TestDataOrigins.Showcase, $"{template.Key}/{limit.PropertyKey}", cancellationToken);
        }

        foreach (var period in template.Periods)
        {
            var (from, to) = period.NextFrom(DateOnly.FromDateTime(now));
            var row = new RevenuePeriod
            {
                OrgId = orgId,
                Name = period.Name,
                FromDate = from,
                ToDate = to,
                Demand = period.Demand,
                AllProperties = period.PropertyKeys is null,
                CreatedAt = now,
                UpdatedAt = now,
                Properties = [.. (period.PropertyKeys ?? []).Where(houses.ContainsKey).Select(key => new RevenuePeriodProperty { OrgId = orgId, PropertyId = houses[key] })],
            };
            db.RevenuePeriods.Add(row);
            await MarkAsync(orgId, TestDataEntities.RevenuePeriod, row.Id, TestDataOrigins.Showcase, $"{template.Key}/{period.Key}", cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    internal async Task RemoveShowcaseRevenueStrategyAsync(Guid orgId, CancellationToken cancellationToken)
    {
        var markers = Markers().Where(m => m.OrgId == orgId && m.Origin == TestDataOrigins.Showcase && RevenueMarkers.Contains(m.EntityType));
        var strategies = markers.Where(m => m.EntityType == TestDataEntities.OrgRevenueStrategy).Select(m => m.EntityId);
        var limits = markers.Where(m => m.EntityType == TestDataEntities.PropertyRevenueLimit).Select(m => m.EntityId);
        var periods = markers.Where(m => m.EntityType == TestDataEntities.RevenuePeriod).Select(m => m.EntityId);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.RevenuePeriods.IgnoreQueryFilters([Tenant]).Where(p => p.OrgId == orgId && periods.Contains(p.Id)).ExecuteDeleteAsync(cancellationToken);
        await db.PropertyRevenueLimits.IgnoreQueryFilters([Tenant]).Where(l => l.OrgId == orgId && limits.Contains(l.Id)).ExecuteDeleteAsync(cancellationToken);
        await db.OrgRevenueStrategies.IgnoreQueryFilters([Tenant]).Where(s => s.OrgId == orgId && strategies.Contains(s.OrgId)).ExecuteDeleteAsync(cancellationToken);
        await markers.ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
