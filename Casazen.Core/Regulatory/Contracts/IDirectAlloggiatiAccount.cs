namespace Casazen.Core.Services;

public interface IDirectAlloggiatiAccount
{
    Task<bool> VerifyAsync(Guid propertyId, CancellationToken ct);

    Task<QuesturaAccountCheck> CheckAsync(Guid propertyId, CancellationToken ct);
}

public enum QuesturaAccountCheck
{
    Verified = 1,
    Refused = 2,
    Unreachable = 3,
    NotVerifiable = 4,
}
