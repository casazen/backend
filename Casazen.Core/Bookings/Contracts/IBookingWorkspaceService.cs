using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;

namespace Casazen.Core.Bookings.Contracts;

public sealed record BookingSummaryFacts(
    string BookingCode,
    string PropertyName,
    string? PropertyShortCode,
    DateOnly Arrival,
    DateOnly Departure,
    int Guests,
    string HolderName,
    BookingSource Source,
    string? ChannelLabel,
    string? ExternalCode,
    BookingStatus Status,
    BookingMoneySummary Money,
    IReadOnlyList<string> StaffNotes);

public interface IBookingWorkspaceService
{
    Task<BookingMoneySummary?> GetMoneyAsync(Guid orgId, Guid bookingId, CancellationToken ct = default);

    Task<BookingSummaryFacts?> GetSummaryAsync(Guid orgId, Guid bookingId, CancellationToken ct = default);
}
