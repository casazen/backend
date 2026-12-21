using Casazen.Core.Authorization;

namespace Casazen.Core.Properties.Contracts;

public sealed record PropertyGroupView(Guid Id, string Name, string Color, int SortOrder, int PropertyCount);

public sealed record PropertyGroupCommand(string? Name, string? Color, int? SortOrder);

public sealed record PropertyPlannerIdentityCommand(string? ShortCode, string? PlannerName, Guid? GroupId);

public sealed record PropertyPlannerIdentityView(Guid PropertyId, string? ShortCode, string? PlannerName, Guid? GroupId);

public interface IPropertyGroupService
{
    Task<IReadOnlyList<PropertyGroupView>> ListAsync(HostScope scope, CancellationToken ct = default);

    Task<PropertyGroupView> CreateAsync(Guid orgId, PropertyGroupCommand command, CancellationToken ct = default);

    Task<PropertyGroupView> UpdateAsync(Guid orgId, Guid groupId, PropertyGroupCommand command, CancellationToken ct = default);

    Task DeleteAsync(Guid orgId, Guid groupId, CancellationToken ct = default);

    Task<PropertyPlannerIdentityView> SetPlannerIdentityAsync(Guid orgId, Guid propertyId, PropertyPlannerIdentityCommand command, CancellationToken ct = default);
}
