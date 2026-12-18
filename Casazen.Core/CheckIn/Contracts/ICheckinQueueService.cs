using Casazen.Core.Authorization;
using Casazen.Core.CheckIn.Services;

namespace Casazen.Core.CheckIn.Contracts;

public sealed record CheckinQueueQuery(CheckinQueueFilter Filter, DateOnly From, DateOnly To, Guid? PropertyId, int Page, int PageSize);

public interface ICheckinQueueService
{
    Task<CheckinQueuePage> ListAsync(Guid orgId, HostScope scope, CheckinQueueQuery query, CancellationToken ct = default);
}
