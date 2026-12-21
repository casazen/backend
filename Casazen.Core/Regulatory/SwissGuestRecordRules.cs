using Casazen.Core.Entities;

namespace Casazen.Core.Regulatory;

/// <remarks>
/// The registration of the guests of a stay in Switzerland (the Ticino police file, the notification of the other cantons, the guest register) reads the
/// names, the date of birth, the nationality and the document of the guest. The sex, the Italian place of birth and the place of issue of the document
/// are fields of the Italian Alloggiati record: a Swiss stay never asks them, so it never lacks them.
/// </remarks>
public static class SwissGuestRecordRules
{
    private static readonly HashSet<string> AlloggiatiOnlyFields = new(StringComparer.Ordinal)
    {
        AlloggiatiRecordRules.FieldGender,
        AlloggiatiRecordRules.FieldBornInItaly,
        AlloggiatiRecordRules.FieldBirthComune,
        AlloggiatiRecordRules.FieldBirthProvince,
        AlloggiatiRecordRules.FieldBirthCountry,
        AlloggiatiRecordRules.FieldDocumentIssuePlace,
    };

    public static IReadOnlyList<string> MissingFields(StayGuest guest)
    {
        ArgumentNullException.ThrowIfNull(guest);

        var missing = AlloggiatiRecordRules.MissingFields(guest);
        return missing.Where(field => !AlloggiatiOnlyFields.Contains(field)).ToList();
    }

    public static IReadOnlyList<string> MissingFieldsOf(StayGuest guest, bool swiss) =>
        swiss ? MissingFields(guest) : AlloggiatiRecordRules.MissingFields(guest);

    public static bool HasAllGuests(Booking booking, IReadOnlyList<StayGuest> guests) =>
        guests.Count == booking.NumberOfGuests && IsDataComplete(guests, Services.FiscalDocumentRules.IsSwiss(booking.Property.Country));

    public static bool IsDataComplete(IReadOnlyList<StayGuest> guests, bool swiss) =>
        swiss
            ? guests.Count > 0
              && AlloggiatiRecordRules.CompositionErrors(guests.Select(g => g.Type).ToList()).Count == 0
              && guests.All(g => MissingFields(g).Count == 0)
            : AlloggiatiRecordRules.IsDataComplete(guests);
}
