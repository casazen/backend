using Casazen.Core.Users.Contracts;
using Casazen.Infrastructure.Data;

namespace Casazen.Infrastructure.Users.Services;

public sealed class UserReferenceLookup(AppDbContext db) : IUserReferenceLookup
{
    public Task<UserReference?> FindAsync(string? userId, CancellationToken ct = default) => UserShortNames.ReferenceOfAsync(db, userId, ct);
}
