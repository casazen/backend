using Casazen.Core.Authorization;

namespace Casazen.Core.Bookings.Contracts;

public interface IBookingMoveService
{
    Task<BookingMoveOptions?> GetTargetsAsync(HostScope scope, Guid bookingId, CancellationToken ct = default);

    Task<BookingMoved> MoveAsync(Guid orgId, Guid bookingId, Guid targetPropertyId, CancellationToken ct = default);
}

public sealed record BookingMoveOptions(Guid BookingId, Guid PropertyId, string? Refusal, IReadOnlyList<BookingMoveCandidate> Targets);

public sealed record BookingMoveCandidate(Guid PropertyId, string Name, bool Available, string? Refusal);

public sealed record BookingMoved(Guid BookingId, Guid FromPropertyId, Guid ToPropertyId, DateTime MovedAt, int OpenServiceRequests);
