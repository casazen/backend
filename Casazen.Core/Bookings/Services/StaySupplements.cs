using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;

namespace Casazen.Core.Services;

/// <summary>A price per night for each child whose age at check-in is from <see cref="FromAge"/> to <see cref="ToAge"/> included; 0 = free.</summary>
public sealed record ChildRateBand(int FromAge, int ToAge, decimal AmountPerNight);

/// <summary>
/// The age bands a host gives the children of a property (<c>Properties.ChildRateBandsJson</c>): at most <see cref="MaxBands"/>, ages 0 to 17,
/// never overlapping. A child whose age is in no band pays nothing, as every child did before the bands existed.
/// </summary>
public static class ChildRateBands
{
    public const int MaxBands = 3;

    public const int MaxChildAge = 17;

    public const decimal MaxAmountPerNight = 1000m;

    public const string InvalidCode = "property_child_rate_bands_invalid";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<ChildRateBand> Normalize(IEnumerable<ChildRateBand>? bands)
    {
        if (bands is null)
            return [];

        var sorted = bands
            .Select(band => band with { AmountPerNight = Math.Round(band.AmountPerNight, 2, MidpointRounding.AwayFromZero) })
            .OrderBy(band => band.FromAge)
            .ToList();

        if (sorted.Count > MaxBands || !sorted.All(IsValid) || Overlap(sorted))
            throw new DomainRuleException(InvalidCode, "PropertyChildRateBandsInvalid");

        return sorted;
    }

    public static string? Serialize(IReadOnlyList<ChildRateBand> bands) =>
        bands.Count == 0 ? null : JsonSerializer.Serialize(bands, Json);

    public static IReadOnlyList<ChildRateBand> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<ChildRateBand>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static decimal AmountFor(IReadOnlyList<ChildRateBand> bands, int age) =>
        bands.FirstOrDefault(band => age >= band.FromAge && age <= band.ToAge)?.AmountPerNight ?? 0m;

    public static bool Charges(IReadOnlyList<ChildRateBand> bands) => bands.Any(band => band.AmountPerNight > 0m);

    public static bool AgeMatters(IReadOnlyList<ChildRateBand> bands)
    {
        var first = AmountFor(bands, 0);
        for (var age = 1; age <= MaxChildAge; age++)
        {
            if (AmountFor(bands, age) != first)
                return true;
        }

        return false;
    }

    private static bool IsValid(ChildRateBand band) =>
        band.FromAge >= 0
        && band.ToAge <= MaxChildAge
        && band.FromAge <= band.ToAge
        && band.AmountPerNight >= 0m
        && band.AmountPerNight <= MaxAmountPerNight;

    private static bool Overlap(List<ChildRateBand> sorted)
    {
        for (var index = 1; index < sorted.Count; index++)
        {
            if (sorted[index].FromAge <= sorted[index - 1].ToAge)
                return true;
        }

        return false;
    }
}

public sealed record ChildSupplementLine(int FromAge, int ToAge, int Children, int Nights, decimal AmountPerNight)
{
    public decimal Total => AmountPerNight * Children * Nights;
}

public sealed record PetSupplement(PetFeeUnit Unit, int Quantity, decimal UnitAmount)
{
    public decimal Total => UnitAmount * Quantity;
}

/// <param name="ChildAgesMatter">The supplement of the children depends on their ages: the checkout asks them.</param>
/// <param name="ChildAgesRequired">It depends on them and they were not given: the children are not priced, and a booking is refused.</param>
public sealed record StaySupplementsQuote(
    IReadOnlyList<ChildSupplementLine> Children,
    PetSupplement? Pets,
    bool ChildAgesMatter,
    bool ChildAgesRequired)
{
    public static StaySupplementsQuote None { get; } = new([], null, false, false);

    public decimal ChildrenTotal => Children.Sum(line => line.Total);

    public decimal PetsTotal => Pets?.Total ?? 0m;

    public decimal Total => ChildrenTotal + PetsTotal;
}

/// <summary>
/// What a stay costs on top of its nights for the children and the pets, as the host set it on the property. Neither supplement is
/// reduced by the length-of-stay discount, and neither counts in the night price a percentage tourist tax is worked out from: the
/// discount is about the nights, and the tax about the lodging, as with the cleaning fee.
/// </summary>
public static class StaySupplements
{
    public static StaySupplementsQuote Quote(
        IReadOnlyList<ChildRateBand> bands,
        decimal? petFee,
        PetFeeUnit? petFeeUnit,
        int nights,
        int children,
        IReadOnlyList<int>? childrenAges,
        bool pets)
    {
        ArgumentNullException.ThrowIfNull(bands);
        ArgumentOutOfRangeException.ThrowIfLessThan(nights, 1);

        var pet = pets && petFee is > 0m ? Pet(petFee.Value, petFeeUnit ?? PetFeeUnit.PerStay, nights) : null;
        if (children <= 0 || !ChildRateBands.Charges(bands))
            return new([], pet, ChildAgesMatter: false, ChildAgesRequired: false);

        if (!ChildRateBands.AgeMatters(bands))
        {
            var flat = new ChildSupplementLine(0, ChildRateBands.MaxChildAge, children, nights, ChildRateBands.AmountFor(bands, 0));
            return new([flat], pet, ChildAgesMatter: false, ChildAgesRequired: false);
        }

        var agesKnown = childrenAges is not null
            && childrenAges.Count == children
            && childrenAges.All(age => age is >= 0 and <= ChildRateBands.MaxChildAge);
        if (!agesKnown)
            return new([], pet, ChildAgesMatter: true, ChildAgesRequired: true);

        var lines = bands
            .Where(band => band.AmountPerNight > 0m)
            .Select(band => new ChildSupplementLine(
                band.FromAge,
                band.ToAge,
                childrenAges!.Count(age => age >= band.FromAge && age <= band.ToAge),
                nights,
                band.AmountPerNight))
            .Where(line => line.Children > 0)
            .ToList();
        return new(lines, pet, ChildAgesMatter: true, ChildAgesRequired: false);
    }

    private static PetSupplement Pet(decimal fee, PetFeeUnit unit, int nights) =>
        new(unit, unit == PetFeeUnit.PerNight ? nights : 1, fee);
}
