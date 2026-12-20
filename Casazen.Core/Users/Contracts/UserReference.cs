namespace Casazen.Core.Users.Contracts;

public sealed record UserReference(string UserId, string? DisplayName);

public interface IUserReferenceLookup
{
    Task<UserReference?> FindAsync(string? userId, CancellationToken ct = default);
}
