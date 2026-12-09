using System.ComponentModel.DataAnnotations;
using Casazen.Core.Services;

namespace Casazen.Web.DTOs;

public class ChildRateBandDto
{
    [Range(0, ChildRateBands.MaxChildAge, ErrorMessage = "PropertyChildRateBandsInvalid")]
    public int FromAge { get; set; }

    [Range(0, ChildRateBands.MaxChildAge, ErrorMessage = "PropertyChildRateBandsInvalid")]
    public int ToAge { get; set; }

    [Range(typeof(decimal), "0", "1000", ParseLimitsInInvariantCulture = true, ConvertValueInInvariantCulture = true,
        ErrorMessage = "PropertyChildRateBandsInvalid")]
    public decimal AmountPerNight { get; set; }

    public ChildRateBand ToBand() => new(FromAge, ToAge, AmountPerNight);

    public static IReadOnlyList<ChildRateBandDto> From(string? json) =>
        ChildRateBands.Parse(json)
            .Select(band => new ChildRateBandDto { FromAge = band.FromAge, ToAge = band.ToAge, AmountPerNight = band.AmountPerNight })
            .ToList();
}
