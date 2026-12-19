namespace Casazen.Core.Users.Contracts;

public interface IUserAccessRecorder
{
    Task RecordAsync(string userId, CancellationToken cancellationToken = default);
}
