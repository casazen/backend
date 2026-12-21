using Casazen.Core.Entities;
using Casazen.Core.Regulatory;

namespace Casazen.Core.Suppliers;

/// <summary>
/// The comune a supplier is looked for in: the ISTAT code when it is known and trusted (the one chosen for the property from
/// the official list), and the name as written otherwise (SU-04). With a code the supplier is matched by code; without one
/// the match stays what it was before the list, by the written name.
/// </summary>
/// <param name="IstatCode">Trusted ISTAT code (6 digits), or <c>null</c>.</param>
/// <param name="Name">The comune as written (the city of a property, a free-text filter), or <c>null</c>.</param>
public sealed record ComuneTarget(string? IstatCode, string? Name)
{
    /// <summary>The comune of a property: its chosen ISTAT code (if any) and its city.</summary>
    public static ComuneTarget ForProperty(Property property)
    {
        ArgumentNullException.ThrowIfNull(property);
        return ForLocation(property.ComuneIstatCode, property.City, property.Latitude, property.Longitude, property.RegionCode, property.Country);
    }

    public static ComuneTarget ForLocation(string? istatCode, string? city, decimal latitude, decimal longitude, string? region, string country)
    {
        var positioned = (latitude != 0m || longitude != 0m)
            && PropertyAddress.IsValidLatitude(latitude) && PropertyAddress.IsValidLongitude(longitude);
        return new ComuneTarget(istatCode, city)
        {
            RegionCode = region,
            Country = country,
            Latitude = positioned ? latitude : null,
            Longitude = positioned ? longitude : null,
        };
    }

    /// <summary>A value typed or sent by a client: six digits are an ISTAT code, anything else a name.</summary>
    public static ComuneTarget FromInput(string? value)
    {
        var trimmed = value?.Trim();
        return ComuneRules.IsIstatCode(trimmed) ? new ComuneTarget(trimmed, null) : new ComuneTarget(null, trimmed);
    }

    // The house itself, when the host placed it: a radius ("entro 20 km da Milano") is measured to it rather than to the centre of its comune.
    public decimal? Latitude { get; init; }

    public decimal? Longitude { get; init; }

    public string? RegionCode { get; init; }

    public string Country { get; init; } = "IT";

    public bool IsEmpty => string.IsNullOrWhiteSpace(IstatCode) && string.IsNullOrWhiteSpace(Name)
        && string.IsNullOrWhiteSpace(RegionCode) && Latitude is null && Longitude is null;
}
