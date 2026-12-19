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
    IReadOnlyList<string> MissingFields,
    AlloggiatiWebStatus? AlloggiatiStatus)
{
    // Without guest.read the caller still tells the guests apart by name and status, never by birth, citizenship or document.
    public static BookingGuestSlotDto From(BookingGuestSlot slot, AlloggiatiWebStatus? alloggiatiStatus, bool personalData) => new(
        slot.Position, slot.Status, slot.Age, slot.Type, slot.FirstName, slot.LastName,
        personalData && slot.DateOfBirth is { } born ? DateOnly.FromDateTime(born) : null,
        personalData ? slot.Citizenship : null,
        personalData ? slot.DocumentType : null,
        personalData ? slot.DocumentNumberMasked : null,
        personalData ? slot.DocumentExpiresOn : null,
        slot.DataSource, slot.MissingFields, alloggiatiStatus);
}

public sealed record BookingGuestSlotsDto(
    int Expected,
    int Saved,
    int Complete,
    IReadOnlyList<BookingGuestSlotDto> Slots,
    AlloggiatiWebStatus? AlloggiatiStatus,
    bool PersonalDataHidden)
{
    public static BookingGuestSlotsDto From(BookingGuestSlots slots, bool personalData) =>
        new(
            slots.Expected,
            slots.Saved,
            slots.Complete,
            slots.Slots.Select(s => BookingGuestSlotDto.From(s, slots.AlloggiatiStatusOf(s), personalData)).ToList(),
            slots.AlloggiatiStatus,
            !personalData);
}
