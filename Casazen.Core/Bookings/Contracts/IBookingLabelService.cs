using Casazen.Core.Authorization;

namespace Casazen.Core.Bookings.Contracts;

public sealed record BookingLabelView(Guid Id, string Name, string Color);

public sealed record BookingLabelUsage(Guid Id, string Name, string Color, int BookingCount);

public static class BookingLabelErrors
{
    public const string Invalid = "booking_label_invalid";

    public const string NameTaken = "booking_label_name_taken";

    public const string NotFound = "booking_label_not_found";
}

public interface IBookingLabelService
{
    Task<IReadOnlyList<BookingLabelUsage>> ListAsync(HostScope scope, CancellationToken ct = default);

    Task<BookingLabelUsage> CreateAsync(HostScope scope, string? name, string? color, CancellationToken ct = default);

    Task<BookingLabelUsage> UpdateAsync(HostScope scope, Guid labelId, string? name, string? color, CancellationToken ct = default);

    Task DeleteAsync(Guid orgId, Guid labelId, CancellationToken ct = default);

    Task<IReadOnlyList<BookingLabelView>> GetForBookingAsync(Guid orgId, Guid bookingId, CancellationToken ct = default);

    Task<IReadOnlyDictionary<Guid, IReadOnlyList<BookingLabelView>>> GetForBookingsAsync(
        Guid orgId, IReadOnlyCollection<Guid> bookingIds, CancellationToken ct = default);

    Task<IReadOnlyList<BookingLabelView>> ReplaceForBookingAsync(Guid orgId, Guid bookingId, IReadOnlyCollection<Guid> labelIds, CancellationToken ct = default);
}
