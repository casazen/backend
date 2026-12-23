using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Properties.Services;

public sealed class PropertyBulkSettingsService(
    AppDbContext db,
    IPropertyService properties,
    IStayDiscountService stayDiscounts,
    TimeProvider timeProvider) : IPropertyBulkSettingsService
{
    private sealed record Plan(Property Property, PropertyBulkChange Change, IReadOnlyList<StayDiscountTier> Tiers);

    public async Task<IReadOnlyList<Property>> FindAsync(HostScope scope, IReadOnlyCollection<Guid> propertyIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(propertyIds);
        var ids = propertyIds.Distinct().ToList();
        if (ids.Count is 0 or > PropertyBulkField.MaxProperties)
            throw new DomainRuleException(PropertyBulkField.PropertiesInvalidCode, "PropertyBulkPropertiesInvalid", PropertyBulkField.MaxProperties);

        var found = await db.Properties.Where(p => p.OrgId == scope.OrgId).InScope(scope).Where(p => ids.Contains(p.Id)).ToListAsync(ct);
        return found.Count == ids.Count ? [.. ids.Select(id => found.Single(p => p.Id == id))] : throw PropertyNotFound();
    }

    public async Task<PropertyBulkResult> PreviewAsync(IReadOnlyList<Property> chosen, string? field, string? value, CancellationToken ct = default)
    {
        var target = PropertyBulkField.Of(field);
        return Result(target, await PlanAsync(chosen, target, value, ct));
    }

    public async Task<PropertyBulkResult> ApplyAsync(IReadOnlyList<Property> chosen, string? field, string? value, CancellationToken ct = default)
    {
        var target = PropertyBulkField.Of(field);
        await using var transaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;
        var plans = await PlanAsync(chosen, target, value, ct);
        foreach (var plan in plans.Where(plan => plan.Change.Changes))
            await WriteAsync(plan, target, ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return Result(target, plans);
    }

    private async Task WriteAsync(Plan plan, PropertyBulkField target, CancellationToken ct)
    {
        if (target is PropertyBulkField.StayDiscount discount)
        {
            _ = await stayDiscounts.ReplaceAsync(plan.Property.Id, With(plan.Tiers, discount, plan.Change.Next), ct) ?? throw PropertyNotFound();
            return;
        }

        target.Write(plan.Property, plan.Change.Next);
        plan.Property.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
        await properties.UpdatePropertyAsync(plan.Property);
    }

    private async Task<IReadOnlyList<Plan>> PlanAsync(IReadOnlyList<Property> chosen, PropertyBulkField target, string? value, CancellationToken ct)
    {
        var next = target.Normalize(value);
        if (target.IsCancellationPolicy && next is not null)
        {
            var policyId = Guid.Parse(next);
            if (!await db.CancellationPolicies.AnyAsync(p => p.Id == policyId, ct))
                throw new DomainRuleException(PropertyService.CancellationPolicyNotFoundCode, "PropertyCancellationPolicyNotFound");
        }

        var tiers = target is PropertyBulkField.StayDiscount ? await TiersOfAsync(chosen, ct) : [];
        return [.. chosen.Select(property => PlanOf(property, target, next, tiers.GetValueOrDefault(property.Id) ?? []))];
    }

    private static Plan PlanOf(Property property, PropertyBulkField target, string? next, IReadOnlyList<StayDiscountTier> tiers)
    {
        string? current;
        if (target is PropertyBulkField.StayDiscount discount)
        {
            PropertyRentalModeRules.EnsureShortRent(property);
            current = PropertyBulkField.StayDiscount.Format(tiers.FirstOrDefault(tier => tier.MinNights == discount.Nights)?.PercentOff);
            StayDiscountRules.Normalize(With(tiers, discount, next));
        }
        else
        {
            current = target.Read(property);
            if (current != next)
                target.EnsureFits(property, next);
        }

        return new Plan(property, new PropertyBulkChange(property.Id, property.Name, property.ShortCode, current, next, current != next), tiers);
    }

    private async Task<Dictionary<Guid, IReadOnlyList<StayDiscountTier>>> TiersOfAsync(IReadOnlyList<Property> chosen, CancellationToken ct)
    {
        var ids = chosen.Select(p => p.Id).ToList();
        var rows = await db.PropertyStayDiscounts.AsNoTracking()
            .Where(d => ids.Contains(d.PropertyId))
            .Select(d => new { d.PropertyId, d.MinNights, d.PercentOff })
            .ToListAsync(ct);
        return rows.GroupBy(d => d.PropertyId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<StayDiscountTier>)[.. g.Select(d => new StayDiscountTier(d.MinNights, d.PercentOff))]);
    }

    private static IReadOnlyList<StayDiscountTier> With(IReadOnlyList<StayDiscountTier> tiers, PropertyBulkField.StayDiscount discount, string? next)
    {
        var others = tiers.Where(tier => tier.MinNights != discount.Nights);
        return next is null
            ? [.. others]
            : [.. others, new StayDiscountTier(discount.Nights, PropertyBulkField.StayDiscount.PercentOf(next))];
    }

    private static PropertyBulkResult Result(PropertyBulkField target, IReadOnlyList<Plan> plans) =>
        new(target.Name, plans.Count(plan => plan.Change.Changes), [.. plans.Select(plan => plan.Change)]);

    private static NotFoundException PropertyNotFound() => new("Property not found") { Code = "property_not_found", MessageKey = "PropertyNotFound" };
}
