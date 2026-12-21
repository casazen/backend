using System.Text.RegularExpressions;
using Casazen.Core.Exceptions;

namespace Casazen.Core.Properties.Services;

public static partial class PropertyGeneralDetails
{
    public const int RegionalCodeMaxLength = 40;

    public const string RegionalCodeInvalidCode = "property_regional_code_invalid";

    public const string StandardOccupancyInvalidCode = "property_standard_occupancy_invalid";

    public const string MinimumOccupancyInvalidCode = "property_minimum_occupancy_invalid";

    public const string LateArrivalInvalidCode = "property_late_arrival_invalid";

    public const string LateArrivalSupplementInvalidCode = "property_late_arrival_supplement_invalid";

    // The regional identifier (CIR, CIS, CIPAT, CIU...) is only stored and shown: its format differs by region and it is never
    // read to derive or check the CIN (D.L. 145/2023), so only its length and characters are checked.
    public static string? NormalizeRegionalCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var code = string.Concat(value.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant();
        return code.Length <= RegionalCodeMaxLength && RegionalCodePattern().IsMatch(code)
            ? code
            : throw new DomainRuleException(RegionalCodeInvalidCode, "PropertyRegionalCodeInvalid");
    }

    public static void EnsureOccupancy(int maxGuests, int? standard, int? minimum)
    {
        if (standard is { } guests && (guests < 1 || guests > maxGuests))
            throw new DomainRuleException(StandardOccupancyInvalidCode, "PropertyStandardOccupancyInvalid", maxGuests);

        if (minimum is { } least && (least < 1 || least > maxGuests || (standard is { } included && least > included)))
            throw new DomainRuleException(MinimumOccupancyInvalidCode, "PropertyMinimumOccupancyInvalid", maxGuests);
    }

    // Same calendar day as the check-in window: a late arrival is a later end of that window, never a time after midnight.
    public static void EnsureLateArrival(TimeOnly? checkInTo, TimeOnly? lateArrivalUntil)
    {
        if (lateArrivalUntil is { } late && checkInTo is { } latest && ToMinutes(late) <= ToMinutes(latest))
            throw new DomainRuleException(LateArrivalInvalidCode, "PropertyLateArrivalInvalid");
    }

    // The agency time is inherited only where it still ends the check-in window of the house later; otherwise the house has no late arrival.
    public static PropertyTimeValue EffectiveLateArrival(TimeOnly? own, TimeOnly? agency, TimeOnly? checkInTo)
    {
        if (own is { } value)
            return new PropertyTimeValue(value, PropertyTimeSource.Property);
        return agency is { } inherited && (checkInTo is not { } latest || ToMinutes(inherited) > ToMinutes(latest))
            ? new PropertyTimeValue(inherited, PropertyTimeSource.Agency)
            : new PropertyTimeValue(null, PropertyTimeSource.Agency);
    }

    public static TimeOnly? ToWholeMinutes(TimeOnly? time) => time is { } value ? new TimeOnly(value.Hour, value.Minute) : null;

    private static int ToMinutes(TimeOnly time) => (time.Hour * 60) + time.Minute;

    [GeneratedRegex("^[A-Z0-9][A-Z0-9./:_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex RegionalCodePattern();
}
