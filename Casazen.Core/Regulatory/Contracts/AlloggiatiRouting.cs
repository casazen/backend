namespace Casazen.Core.Services;

public interface IDirectAlloggiatiAccount
{
    Task<bool> VerifyAsync(Guid propertyId, CancellationToken ct);
}

public interface IDirectAlloggiatiRoute
{
    Task<DateOnly?> EffectiveFromAsync(Guid orgId, Guid propertyId, CancellationToken ct);
}
