using Casazen.Core.Authorization;
using Casazen.Core.Entities;

namespace Casazen.Core.Properties.Contracts;

public sealed record PropertyBulkChange(Guid PropertyId, string Name, string? ShortCode, string? Current, string? Next, bool Changes);

public sealed record PropertyBulkResult(string Field, int ChangedCount, IReadOnlyList<PropertyBulkChange> Items);

public interface IPropertyBulkSettingsService
{
    Task<IReadOnlyList<Property>> FindAsync(HostScope scope, IReadOnlyCollection<Guid> propertyIds, CancellationToken ct = default);

    Task<PropertyBulkResult> PreviewAsync(IReadOnlyList<Property> properties, string? field, string? value, CancellationToken ct = default);

    Task<PropertyBulkResult> ApplyAsync(IReadOnlyList<Property> properties, string? field, string? value, CancellationToken ct = default);
}
