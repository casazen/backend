using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;

namespace Casazen.Core.Bookings.Contracts;

public sealed record BookingChargeInput(string? Name, decimal Amount);

public sealed record BookingChargeCollection(PaymentMethod Method, DateOnly? ReceivedOn);

public sealed record BookingChargeLink(string Url, bool Sent);

public static class BookingChargeRules
{
    public const int NameMaxLength = 120;

    public const decimal MaxAmount = 10_000m;
}

public interface IBookingChargeService
{
    Task<BookingMoneyCharge> AddAsync(Guid orgId, Guid bookingId, BookingChargeInput input, string userId, CancellationToken ct = default);

    Task RemoveAsync(Guid orgId, Guid bookingId, Guid chargeId, CancellationToken ct = default);

    Task<BookingMoneyCharge> CollectAsync(Guid orgId, Guid bookingId, Guid chargeId, BookingChargeCollection collection, CancellationToken ct = default);

    Task<BookingChargeLink> ShareLinkAsync(Guid orgId, Guid bookingId, Guid chargeId, bool send, string userId, CancellationToken ct = default);
}
