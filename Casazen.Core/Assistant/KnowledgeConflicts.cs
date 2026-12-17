using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.GuestPortal;

namespace Casazen.Core.Assistant;

/// <summary>
/// The listing and the house guide say different things about the same topic. The host chooses which one is right: <paramref name="GuideProposal"/> is the text of
/// the guide field rewritten to agree with the listing, <paramref name="ListingProposal"/> the listing time that agrees with the guide; either is <c>null</c> when
/// the change cannot be written for the host and the screen sends to the field instead.
/// </summary>
/// <param name="Code">Stable code of the conflict, one per kind: <see cref="KnowledgeConflicts.CheckInTime"/>, <see cref="KnowledgeConflicts.CheckOutTime"/>, <see cref="KnowledgeConflicts.ParkingCost"/>.</param>
/// <param name="ListingField">The field of the listing (one of <see cref="ListingFactSources"/>).</param>
/// <param name="GuideField">The field of the guide (one of <see cref="HouseGuideFactSources"/>, without the prefix).</param>
public sealed record KnowledgeConflict(
    string Code,
    KnowledgeTopic Topic,
    string ListingField,
    string ListingValue,
    string GuideField,
    string GuideValue,
    string? GuideProposal,
    TimeOnly? ListingProposal);

/// <summary>
/// Finds, pure, where the listing of a property and its house guide disagree on something both state in a form that can be compared: the check-in time, the
/// check-out time, whether parking is free or paid. A guide that does not mention a value is never a conflict, and neither is a guide that adds a later time to
/// a window the listing leaves open.
/// </summary>
public static partial class KnowledgeConflicts
{
    public const string CheckInTime = "check_in_time";
    public const string CheckOutTime = "check_out_time";
    public const string ParkingCost = "parking_cost";

    public static IReadOnlyList<KnowledgeConflict> Detect(Property property, GuestHouseGuide? guide)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (guide is null)
            return [];

        var conflicts = new List<KnowledgeConflict>();
        if (CheckIn(property, guide.CheckInHours) is { } checkIn)
            conflicts.Add(checkIn);
        if (CheckOut(property, guide.CheckOutHours) is { } checkOut)
            conflicts.Add(checkOut);
        if (Parking(property, guide.Parking) is { } parking)
            conflicts.Add(parking);
        return conflicts;
    }

    public static IReadOnlyList<TimeOnly> TimesIn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var times = new List<TimeOnly>();
        foreach (Match match in TimeToken().Matches(text))
        {
            var time = new TimeOnly(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
            if (!times.Contains(time))
                times.Add(time);
        }

        return times;
    }

    private static KnowledgeConflict? CheckIn(Property property, string? text)
    {
        var times = TimesIn(text);
        if (property.CheckInFrom is not { } from || times.Count == 0 || times.Contains(from))
            return null;

        // «entro le 20:00» names the end of the window, which the listing may already hold.
        if (times.Count == 1 && property.CheckInTo is { } to && times[0] == to)
            return null;

        return new KnowledgeConflict(
            CheckInTime,
            KnowledgeTopic.CheckIn,
            ListingFactSources.CheckInWindow,
            Format(from),
            FieldOf(HouseGuideFactSources.CheckInHours),
            text!.Trim(),
            Replace(text!, times[0], from),
            times[0]);
    }

    private static KnowledgeConflict? CheckOut(Property property, string? text)
    {
        var times = TimesIn(text);
        if (property.CheckOutBy is not { } by || times.Count == 0 || times.Contains(by))
            return null;

        var guideTime = times[^1];
        return new KnowledgeConflict(
            CheckOutTime,
            KnowledgeTopic.CheckOut,
            ListingFactSources.CheckOutBy,
            Format(by),
            FieldOf(HouseGuideFactSources.CheckOutHours),
            text!.Trim(),
            Replace(text!, guideTime, by),
            guideTime);
    }

    private static KnowledgeConflict? Parking(Property property, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var amenities = property.Amenities ?? [];
        var listingFree = amenities.Contains(PropertyAmenity.FreeParking);
        var listingPaid = amenities.Contains(PropertyAmenity.PaidParking);
        if (listingFree == listingPaid)
            return null;

        var guideFree = FreeWords().IsMatch(text);
        var guidePaid = PaidWords().IsMatch(text);
        if (guideFree == guidePaid || guideFree == listingFree)
            return null;

        return new KnowledgeConflict(
            ParkingCost,
            KnowledgeTopic.Parking,
            ListingFactSources.Amenities,
            listingFree ? "FreeParking" : "PaidParking",
            FieldOf(HouseGuideFactSources.Parking),
            text.Trim(),
            null,
            null);
    }

    private static string FieldOf(string source) => HouseGuideFactSources.FieldOf(source);

    private static string Format(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string Replace(string text, TimeOnly wrong, TimeOnly right) =>
        TimeToken().Replace(text, match =>
            new TimeOnly(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)) == wrong
                ? Format(right)
                : match.Value).Trim();

    [GeneratedRegex(@"(?<![\d:.,])([01]?\d|2[0-3])[:.]([0-5]\d)(?![\d])", RegexOptions.CultureInvariant)]
    private static partial Regex TimeToken();

    [GeneratedRegex(@"\b(?:gratuit[oaie]|gratis|free(?:\s+of\s+charge)?|senza\s+costi?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FreeWords();

    [GeneratedRegex(@"\b(?:a\s+pagamento|pagamento|paid|a\s+fee|costo|costi|tariffa|euro)\b|€", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PaidWords();
}
