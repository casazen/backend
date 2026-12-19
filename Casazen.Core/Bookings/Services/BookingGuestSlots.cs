using Casazen.Core.Entities;
using Casazen.Core.Regulatory;

namespace Casazen.Core.Bookings.Services;

public enum GuestSlotStatus
{
    Empty,
    ToComplete,
    DocumentToVerify,
    Complete,
}

public enum GuestSlotAge
{
    Unknown,
    Adult,
    Minor,
}

// The document number is never in a slot, only its masked form: the row can be told apart without exposing the document.
public sealed record BookingGuestSlot(
    int Position,
    GuestSlotStatus Status,
    GuestSlotAge Age,
    StayGuestType? Type,
    string? FirstName,
    string? LastName,
    DateTime? DateOfBirth,
    string? Citizenship,
    GuestDocumentType? DocumentType,
    string? DocumentNumberMasked,
    DateOnly? DocumentExpiresOn,
    StayGuestDataSource? DataSource,
    IReadOnlyList<string> MissingFields);

// The Alloggiati communication is one per stay: every saved guest is a line of it, so a slot reads the stay's status.
public sealed record BookingGuestSlots(int Expected, int Saved, int Complete, IReadOnlyList<BookingGuestSlot> Slots)
{
    public AlloggiatiWebStatus? AlloggiatiStatus { get; init; }

    public AlloggiatiWebStatus? AlloggiatiStatusOf(BookingGuestSlot slot) =>
        slot.Status == GuestSlotStatus.Empty ? null : AlloggiatiStatus;
}

public static class BookingGuestSlotRules
{
    public const int AdultAge = 18;

    public static BookingGuestSlots Of(
        int expected, IReadOnlyList<StayGuest> guests, DateOnly arrival, bool swiss, bool identityAwaitsOperator, Func<string?, string?> mask)
    {
        ArgumentNullException.ThrowIfNull(guests);
        ArgumentNullException.ThrowIfNull(mask);
        var ordered = guests.OrderBy(g => g.Position).ToList();
        var count = Math.Max(Math.Max(expected, 0), ordered.Count);
        var slots = Enumerable.Range(0, count)
            .Select(i => i < ordered.Count ? Filled(i + 1, ordered[i], arrival, swiss, identityAwaitsOperator, mask) : Empty(i + 1))
            .ToList();
        return new BookingGuestSlots(expected, ordered.Count, slots.Count(s => s.Status == GuestSlotStatus.Complete), slots);
    }

    public static GuestSlotAge AgeOn(DateTime? dateOfBirth, DateOnly day)
    {
        if (dateOfBirth is not { } born)
            return GuestSlotAge.Unknown;
        var birth = DateOnly.FromDateTime(born);
        var age = day.Year - birth.Year - (day < birth.AddYears(day.Year - birth.Year) ? 1 : 0);
        return age >= AdultAge ? GuestSlotAge.Adult : GuestSlotAge.Minor;
    }

    private static BookingGuestSlot Filled(
        int position, StayGuest guest, DateOnly arrival, bool swiss, bool identityAwaitsOperator, Func<string?, string?> mask)
    {
        var missing = SwissGuestRecordRules.MissingFieldsOf(guest, swiss);
        // The identity check of a stay is made on the guest who holds the document of the booking: the one an operator still has to look at.
        var toVerify = AlloggiatiRecordRules.HasInvalidStoredDocumentNumber(guest)
            || (identityAwaitsOperator && AlloggiatiRecordRules.RequiresDocument(guest.Type));
        var status = missing.Count > 0 ? GuestSlotStatus.ToComplete : toVerify ? GuestSlotStatus.DocumentToVerify : GuestSlotStatus.Complete;
        var citizenship = string.IsNullOrWhiteSpace(guest.CitizenshipName) ? guest.CitizenshipCode : guest.CitizenshipName;
        return new BookingGuestSlot(
            position, status, AgeOn(guest.DateOfBirth, arrival), guest.Type, guest.FirstName, guest.LastName, guest.DateOfBirth, citizenship,
            guest.DocumentType, mask(guest.DocumentNumber), guest.DocumentExpiresOn, guest.DataSource, missing);
    }

    private static BookingGuestSlot Empty(int position) =>
        new(position, GuestSlotStatus.Empty, GuestSlotAge.Unknown, null, null, null, null, null, null, null, null, null, []);
}
