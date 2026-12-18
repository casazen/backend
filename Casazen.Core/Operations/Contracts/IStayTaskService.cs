using Casazen.Core.Authorization;
using Casazen.Core.Operations.Services;

namespace Casazen.Core.Operations.Contracts;

public interface IStayTaskService
{
    Task<StayTaskPage> ListAsync(
        Guid orgId, HostScope scope, DateOnly from, DateOnly to, StayTaskWho who, IReadOnlySet<string>? types, Guid? propertyId, CancellationToken ct = default);
}
