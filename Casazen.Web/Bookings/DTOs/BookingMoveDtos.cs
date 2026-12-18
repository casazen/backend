using System.ComponentModel.DataAnnotations;
using Casazen.Core.Bookings.Contracts;

namespace Casazen.Web.Bookings.DTOs;

public sealed class BookingMoveRequest
{
    [Required(ErrorMessage = "PropertyRequired")]
    public Guid? PropertyId { get; init; }
}

public sealed record BookingMoveCandidateDto(Guid PropertyId, string Name, bool Available, string? Refusal);

public sealed record BookingMoveOptionsDto(Guid BookingId, Guid PropertyId, bool Movable, string? Refusal, IReadOnlyList<BookingMoveCandidateDto> Targets)
{
    public static BookingMoveOptionsDto From(BookingMoveOptions options) => new(
        options.BookingId,
        options.PropertyId,
        options.Refusal is null,
        options.Refusal,
        options.Targets.Select(t => new BookingMoveCandidateDto(t.PropertyId, t.Name, t.Available, t.Refusal)).ToList());
}

public sealed record BookingMovedDto(Guid BookingId, Guid FromPropertyId, Guid ToPropertyId, DateTime MovedAt, int OpenServiceRequests)
{
    public static BookingMovedDto From(BookingMoved moved) =>
        new(moved.BookingId, moved.FromPropertyId, moved.ToPropertyId, moved.MovedAt, moved.OpenServiceRequests);
}
