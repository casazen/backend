namespace Casazen.Core.Organizations.Contracts;

public interface ILongRentInternalService
{
    Task<bool?> SetAsync(Guid orgId, bool enabled, CancellationToken ct = default);
}
