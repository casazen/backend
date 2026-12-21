using Casazen.Core.Authorization;
using Casazen.Core.Exceptions;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Entities;
using Casazen.Core.Properties.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Casazen.Infrastructure.Properties.Services;

public sealed class PropertyGroupService(AppDbContext db, TimeProvider? timeProvider = null) : IPropertyGroupService
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<IReadOnlyList<PropertyGroupView>> ListAsync(HostScope scope, CancellationToken ct = default)
    {
        var groups = await db.PropertyGroups.AsNoTracking()
            .Where(g => g.OrgId == scope.OrgId)
            .OrderBy(g => g.SortOrder).ThenBy(g => g.Name)
            .ToListAsync(ct);
        var counts = await db.Properties.AsNoTracking()
            .InScope(scope)
            .Where(p => p.PropertyGroupId != null)
            .GroupBy(p => p.PropertyGroupId!.Value)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        return groups.Select(g => View(g, counts.GetValueOrDefault(g.Id))).ToList();
    }

    public async Task<PropertyGroupView> CreateAsync(Guid orgId, PropertyGroupCommand command, CancellationToken ct = default)
    {
        var (name, color) = Validate(command);
        await EnsureNameFreeAsync(orgId, name, null, ct);
        var now = _clock.GetUtcNow().UtcDateTime;
        var sortOrder = command.SortOrder
            ?? (await db.PropertyGroups.Where(g => g.OrgId == orgId).MaxAsync(g => (int?)g.SortOrder, ct) ?? -1) + 1;
        var group = new PropertyGroup { OrgId = orgId, Name = name, Color = color, SortOrder = sortOrder, CreatedAt = now, UpdatedAt = now };
        db.PropertyGroups.Add(group);
        await SaveAsync(ct);
        return View(group, 0);
    }

    public async Task<PropertyGroupView> UpdateAsync(Guid orgId, Guid groupId, PropertyGroupCommand command, CancellationToken ct = default)
    {
        var group = await FindGroupAsync(orgId, groupId, ct);
        var (name, color) = Validate(command);
        await EnsureNameFreeAsync(orgId, name, groupId, ct);
        group.Name = name;
        group.Color = color;
        if (command.SortOrder is { } order)
            group.SortOrder = order;
        group.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await SaveAsync(ct);
        var count = await db.Properties.CountAsync(p => p.OrgId == orgId && p.PropertyGroupId == groupId, ct);
        return View(group, count);
    }

    public async Task DeleteAsync(Guid orgId, Guid groupId, CancellationToken ct = default)
    {
        var group = await FindGroupAsync(orgId, groupId, ct);
        // Soft-deleted properties keep the reference too: clearing it by hand covers them, the FK rule covers the rest.
        await db.Properties.IgnoreQueryFilters()
            .Where(p => p.OrgId == orgId && p.PropertyGroupId == groupId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.PropertyGroupId, (Guid?)null), ct);
        db.PropertyGroups.Remove(group);
        await db.SaveChangesAsync(ct);
    }

    public async Task<PropertyPlannerIdentityView> SetPlannerIdentityAsync(Guid orgId, Guid propertyId, PropertyPlannerIdentityCommand command, CancellationToken ct = default)
    {
        var shortCode = PropertyPlannerIdentity.NormalizeShortCode(command.ShortCode);
        if (!PropertyPlannerIdentity.IsValidShortCode(shortCode))
            throw new DomainRuleException(PropertyPlannerIdentity.ShortCodeInvalidCode, "PropertyShortCodeInvalid");
        var plannerName = PropertyPlannerIdentity.NormalizePlannerName(command.PlannerName);
        if (!PropertyPlannerIdentity.IsValidPlannerName(plannerName))
            throw new DomainRuleException(PropertyPlannerIdentity.PlannerNameTooLongCode, "PropertyPlannerNameTooLong", PropertyPlannerIdentity.PlannerNameMaxLength);

        var property = await db.Properties.FirstOrDefaultAsync(p => p.Id == propertyId && p.OrgId == orgId, ct)
            ?? throw new NotFoundException($"Property {propertyId} not found") { Code = "property_not_found", MessageKey = "PropertyNotFound" };
        if (command.GroupId is { } groupId)
            await FindGroupAsync(orgId, groupId, ct);
        if (shortCode is not null && await db.Properties.AnyAsync(p => p.OrgId == orgId && p.Id != propertyId && p.ShortCode == shortCode, ct))
            throw ShortCodeTaken();

        property.ShortCode = shortCode;
        property.PlannerName = plannerName;
        property.PropertyGroupId = command.GroupId;
        property.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex, PropertyPlannerIdentity.ShortCodeIndexName))
        {
            throw ShortCodeTaken();
        }
        return new PropertyPlannerIdentityView(property.Id, property.ShortCode, property.PlannerName, property.PropertyGroupId);
    }

    private static (string Name, string Color) Validate(PropertyGroupCommand command)
    {
        var name = command.Name?.Trim();
        var color = PropertyPlannerIdentity.NormalizeColor(command.Color);
        if (string.IsNullOrEmpty(name) || name.Length > PropertyGroup.NameMaxLength || !PropertyPlannerIdentity.IsValidColor(color)
            || command.SortOrder is < 0)
            throw new DomainRuleException(PropertyPlannerIdentity.GroupInvalidCode, "PropertyGroupInvalid", PropertyGroup.NameMaxLength);
        return (name, color!);
    }

    private async Task EnsureNameFreeAsync(Guid orgId, string name, Guid? exceptId, CancellationToken ct)
    {
        var lowered = name.ToLower();
        if (await db.PropertyGroups.AnyAsync(g => g.OrgId == orgId && g.Id != exceptId && g.Name.ToLower() == lowered, ct))
            throw NameTaken();
    }

    private async Task<PropertyGroup> FindGroupAsync(Guid orgId, Guid groupId, CancellationToken ct) =>
        await db.PropertyGroups.FirstOrDefaultAsync(g => g.Id == groupId && g.OrgId == orgId, ct)
        ?? throw new NotFoundException($"Property group {groupId} not found")
        {
            Code = PropertyPlannerIdentity.GroupNotFoundCode,
            MessageKey = "PropertyGroupNotFound",
        };

    private async Task SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex, PropertyGroup.NameIndexName))
        {
            throw NameTaken();
        }
    }

    private static bool IsUniqueViolation(DbUpdateException ex, string indexName) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg && pg.ConstraintName == indexName;

    private static DomainConflictException ShortCodeTaken() =>
        new(PropertyPlannerIdentity.ShortCodeTakenCode, "PropertyShortCodeTaken");

    private static DomainConflictException NameTaken() =>
        new(PropertyPlannerIdentity.GroupNameTakenCode, "PropertyGroupNameTaken");

    private static PropertyGroupView View(PropertyGroup group, int count) =>
        new(group.Id, group.Name, group.Color, group.SortOrder, count);
}
