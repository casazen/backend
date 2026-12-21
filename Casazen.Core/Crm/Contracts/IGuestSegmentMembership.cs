using Casazen.Core.Authorization;

namespace Casazen.Core.Crm.Contracts;

public interface IGuestSegmentMembership
{
    // Null when the caller does not see the group or its rules do not read: the guest list then answers 404, as for an unknown group.
    Task<IQueryable<Guid>?> ProfileIdsAsync(HostScope scope, Guid segmentId, CancellationToken cancellationToken = default);
}
