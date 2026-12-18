using Casazen.Core.Properties.Services;

namespace Casazen.Core.Properties.Contracts;

public interface IPropertyCompletenessService
{
    Task<PropertyCompletenessReport?> GetAsync(Guid orgId, Guid propertyId, CancellationToken ct = default);
}
