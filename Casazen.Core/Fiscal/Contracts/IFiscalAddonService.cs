namespace Casazen.Core.Services;

public interface IFiscalAddonService
{
    Task<bool> IsActiveAsync(Guid orgId, CancellationToken ct = default);
}
