using Casazen.Core.Bookings.Services;
using Casazen.Core.Entities;

namespace Casazen.Web.Bookings.DTOs;

public sealed record BookingGuestSlotDto(
    int Position,
    GuestSlotStatus Status,
    GuestSlotAge Age,
    StayGuestType? Type,
    string? FirstName,
    string? LastName,
    DateOnly? DateOfBirth,
    string? Citizenship,
    GuestDocumentType? DocumentType,
    string? DocumentNumberMasked,
    DateOnly? DocumentExpiresOn,
    StayGuestDataSource? DataSource,
    IReadOnlyList<string> MissingFields)
{
    public static BookingGuestSlotDto From(BookingGuestSlot slot) => new(
        slot.Position, slot.Status, slot.Age, slot.Type, slot.FirstName, slot.LastName,
        slot.DateOfBirth is { } born ? DateOnly.FromDateTime(born) : null, slot.Citizenship, slot.DocumentType, slot.DocumentNumberMasked,
        slot.DocumentExpiresOn, slot.DataSource, slot.MissingFields);
}

public sealed record BookingGuestSlotsDto(int Expected, int Saved, int Complete, IReadOnlyList<BookingGuestSlotDto> Slots)
{
    public static BookingGuestSlotsDto From(BookingGuestSlots slots) =>
        new(slots.Expected, slots.Saved, slots.Complete, slots.Slots.Select(BookingGuestSlotDto.From).ToList());
}
