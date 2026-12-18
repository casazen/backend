using Casazen.Core.Bookings.Enums;

namespace Casazen.Core.Bookings.Contracts;

public sealed record BookingNoteView(
    Guid Id, BookingNoteAudience Audience, string Text, string AuthorName, string AuthorUserId, DateTime CreatedAt, DateTime UpdatedAt);

public sealed record BookingNoteAuthor(string UserId, bool IsAdmin);

public interface IBookingNoteService
{
    Task<IReadOnlyList<BookingNoteView>> ListAsync(Guid orgId, Guid bookingId, BookingNoteAudience? audience, CancellationToken ct = default);

    Task<BookingNoteView> CreateAsync(Guid orgId, Guid bookingId, BookingNoteAudience? audience, string? text, BookingNoteAuthor author, CancellationToken ct = default);

    Task<BookingNoteView> UpdateAsync(Guid orgId, Guid bookingId, Guid noteId, string? text, BookingNoteAuthor author, CancellationToken ct = default);

    Task DeleteAsync(Guid orgId, Guid bookingId, Guid noteId, BookingNoteAuthor author, CancellationToken ct = default);
}
