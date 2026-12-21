namespace Casazen.Core.Services;

public interface ICheckInAiAccess
{
    Task<bool> AllowsAsync(Guid orgId, CancellationToken ct);
}
