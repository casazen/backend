using Casazen.Core.Entities;

namespace Casazen.Core.Regulatory;

/// <summary>
/// What the check-in asks of the guests of a property in canton Ticino on top of the Alloggiati record (NF-132, casazen/backend#979), as names of
/// <c>requiredGuestFields</c>: the properties of the guest form (<c>StayGuestSubmitDto</c>), the same convention as the statistical fields of a region
/// (<see cref="IstatGuestFieldLists"/>). The page asks exactly these; the server decides what blocks.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><see cref="DocumentType"/>, <see cref="DocumentNumber"/>: the document of every guest the police file notifies on their own row
/// (<see cref="TicinoPoliceFile.NotifiedPositions"/>: every adult, family and group members included, or every minor of a stay without adults; in a
/// group of six or more only its leader), not only of the head. Required: the check-in and the wizard do not complete without them.</item>
/// <item><see cref="ResidenceStreet"/>, <see cref="ResidencePostalCode"/>, <see cref="ResidenceCityName"/>, <see cref="ResidenceCountryName"/> (the
/// place of residence as the form already asks it: in Italy the comune, abroad the state): «Indirizzo», «CAP», «Domicilio», «Nazione» of the file.
/// Asked but optional: a guest without them is still a valid row of the file.</item>
/// <item>The plate of the car is asked once for the stay (<c>askVehiclePlate</c>), never per guest, and is optional.</item>
/// </list>
/// </remarks>
public static class TicinoCheckInFields
{
    public const string DocumentType = nameof(StayGuest.DocumentType);
    public const string DocumentNumber = nameof(StayGuest.DocumentNumber);
    public const string ResidenceStreet = nameof(StayGuest.ResidenceStreet);
    public const string ResidencePostalCode = nameof(StayGuest.ResidencePostalCode);
    public const string ResidenceCityName = nameof(StayGuest.ResidenceCityName);
    public const string ResidenceCountryName = nameof(StayGuest.ResidenceCountryName);

    public static IReadOnlyList<string> Required { get; } =
        [DocumentType, DocumentNumber, ResidenceStreet, ResidencePostalCode, ResidenceCityName, ResidenceCountryName];

    /// <summary>
    /// The home of the guest as the registration of the other cantons and the guest register read it, all optional. Asking them is also what tells the
    /// page a stay is in Switzerland: it then never asks the Italian place of birth, the sex or the place of issue of the document.
    /// </summary>
    public static IReadOnlyList<string> SwissHome { get; } = [ResidenceStreet, ResidencePostalCode, ResidenceCityName, ResidenceCountryName];

    public static IReadOnlyList<string> AskedOf(IReadOnlyList<string> statisticalFields, bool inTicino, bool inSwitzerland = false)
    {
        ArgumentNullException.ThrowIfNull(statisticalFields);
        if (inTicino)
            return [.. statisticalFields, .. Required];

        return inSwitzerland ? [.. statisticalFields, .. SwissHome] : statisticalFields;
    }
}
