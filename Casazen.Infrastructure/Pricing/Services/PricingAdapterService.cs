using Casazen.Core.Entities;
using Casazen.Core.Pricing;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public class PricingAdapterService(
    AppDbContext db,
    IPricingAdapterConfigRepository configRepository,
    ILogger<PricingAdapterService> logger,
    TimeProvider timeProvider,
    IConfiguration? configuration = null) : IPricingAdapterService
{
    public async Task<PricingAdapterConfig?> GetConfigAsync(Guid propertyId)
    {
        return await configRepository.GetByPropertyIdAsync(propertyId);
    }

    public async Task<PricingAdapterConfig> SaveConfigAsync(PricingAdapterConfig config)
    {
        config.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
        if (config.Id == Guid.Empty)
        {
            config.Id = Guid.NewGuid();
            return await configRepository.AddAsync(config);
        }

        await configRepository.UpdateAsync(config);
        return config;
    }

    public async Task DisableConfigAsync(Guid propertyId, CancellationToken cancellationToken = default)
    {
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, (PostgresAdvisoryLocks.Scope.SeasonalPriceSuggestions, propertyId.ToString("N")));

        var config = await db.PricingAdapterConfigs.FirstOrDefaultAsync(c => c.PropertyId == propertyId, cancellationToken);
        if (config is null)
            return;

        config.IsEnabled = false;
        config.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
        db.SeasonalPriceSuggestions.RemoveRange(
            await db.SeasonalPriceSuggestions.Where(s => s.PropertyId == propertyId).ToListAsync(cancellationToken));
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        logger.LogInformation("Disabled seasonal price suggestions for property {PropertyId}", propertyId);
    }

    public async Task<SeasonalSuggestionRunResult> RegenerateSuggestionsAsync(
        Guid propertyId,
        bool onlyIfDue,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await RegenerateLockedAsync(propertyId, onlyIfDue, cancellationToken);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task<SeasonalSuggestionRunResult> RegenerateLockedAsync(
        Guid propertyId,
        bool onlyIfDue,
        CancellationToken cancellationToken)
    {
        await using var transaction = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(
            db, cancellationToken, (PostgresAdvisoryLocks.Scope.SeasonalPriceSuggestions, propertyId.ToString("N")));

        var config = await db.PricingAdapterConfigs.FirstOrDefaultAsync(c => c.PropertyId == propertyId, cancellationToken);
        if (config is not { IsEnabled: true })
            return new SeasonalSuggestionRunResult(SeasonalSuggestionRunStatus.NotEnabled, 0, null);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var today = timeProvider.TodayInRomeAsDateOnly();
        if (onlyIfDue && !SeasonalSuggestionSchedule.IsDue(config.AdaptationFrequency, config.LastAdaptedAt, today))
            return new SeasonalSuggestionRunResult(SeasonalSuggestionRunStatus.NotDue, 0, null);

        var property = await db.Properties
            .AsNoTracking()
            .Where(p => p.Id == propertyId)
            .Select(p => new { p.NightlyRate, p.OrgId })
            .SingleAsync(cancellationToken);
        if (!await CommercialModuleAccess.HasAsync(db, property.OrgId, CommercialAddon.Pricing, configuration, cancellationToken))
            return new SeasonalSuggestionRunResult(SeasonalSuggestionRunStatus.NotEnabled, 0, null);

        var existing = await db.SeasonalPriceSuggestions
            .Where(s => s.PropertyId == propertyId)
            .ToListAsync(cancellationToken);

        if (property.NightlyRate <= 0)
        {
            db.SeasonalPriceSuggestions.RemoveRange(existing);
            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);
            logger.LogWarning(
                "Seasonal price suggestions not computed for property {PropertyId}: no nightly rate", propertyId);
            return new SeasonalSuggestionRunResult(SeasonalSuggestionRunStatus.BasePriceMissing, 0, null);
        }

        var window = SeasonalPriceCalculator.Window(today, property.NightlyRate, SeasonalPricingRules.From(config));
        var byDate = existing.ToDictionary(s => s.StayDate);
        foreach (var day in window)
        {
            if (!byDate.Remove(day.Date, out var row))
            {
                row = new SeasonalPriceSuggestion { PropertyId = propertyId, OrgId = property.OrgId, StayDate = day.Date };
                db.SeasonalPriceSuggestions.Add(row);
            }

            row.BasePrice = day.BasePrice;
            row.SuggestedPrice = day.SuggestedPrice;
            row.Multiplier = day.Multiplier;
            row.Rule = day.Rule;
            row.Holiday = day.Holiday;
            row.ComputedAt = now;
        }

        db.SeasonalPriceSuggestions.RemoveRange(byDate.Values);

        config.LastAdaptedAt = now;
        config.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);

        logger.LogInformation(
            "Computed {Days} seasonal price suggestions for property {PropertyId}", window.Count, propertyId);
        return new SeasonalSuggestionRunResult(SeasonalSuggestionRunStatus.Computed, window.Count, now);
    }

    public async Task<IReadOnlyList<SeasonalPriceSuggestion>> GetSuggestionsAsync(
        Guid propertyId,
        CancellationToken cancellationToken = default)
    {
        return await db.SeasonalPriceSuggestions
            .AsNoTracking()
            .Where(s => s.PropertyId == propertyId)
            .OrderBy(s => s.StayDate)
            .ToListAsync(cancellationToken);
    }

    public async Task<int> ApplySuggestionsAsync(
        Guid propertyId,
        IReadOnlyList<SeasonalPriceApplyItem> items,
        CancellationToken cancellationToken = default)
    {
        var rows = await db.SeasonalPriceSuggestions
            .Where(s => s.PropertyId == propertyId)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
            return 0;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var selected = items.Count == 0
            ? rows
            : rows.Where(r => items.Any(i => i.Date == r.StayDate)).ToList();
        var byDate = items.ToDictionary(i => i.Date, i => i.Price);

        foreach (var row in selected)
        {
            var edited = byDate.TryGetValue(row.StayDate, out var price) ? price : null;
            row.AppliedPrice = edited is { } value && value > 0 ? decimal.Round(value, 2) : row.SuggestedPrice;
            row.AppliedAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation(
            "Host applied {Count} seasonal prices for property {PropertyId}", selected.Count, propertyId);
        return selected.Count;
    }

    public async Task<IReadOnlyDictionary<DateOnly, decimal>> GetAppliedNightlyPricesAsync(
        Guid propertyId,
        DateOnly fromInclusive,
        DateOnly toExclusive,
        CancellationToken cancellationToken = default)
    {
        var seasonal = await db.SeasonalPriceSuggestions
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(s => s.PropertyId == propertyId
                && s.AppliedPrice != null
                && s.StayDate >= fromInclusive
                && s.StayDate < toExclusive)
            .ToDictionaryAsync(s => s.StayDate, s => s.AppliedPrice!.Value, cancellationToken);

        var dayPrices = await db.PropertyDayRules
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .Where(r => r.PropertyId == propertyId
                && r.Price != null
                && r.StayDate >= fromInclusive
                && r.StayDate < toExclusive)
            .Select(r => new { r.StayDate, Price = r.Price!.Value })
            .ToListAsync(cancellationToken);

        return DayRulePricing.HostPrices(
            seasonal,
            dayPrices.ToDictionary(row => row.StayDate, row => new DayRuleValues(Price: row.Price)));
    }
}
