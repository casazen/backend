using System.Text.Json;
using Casazen.Core.Entities;

namespace Casazen.Core.Services;

public sealed record MarketingCategoryChoices
{
    public string[] Interests { get; init; } = [];
    public string[] DismissedInterests { get; init; } = [];
    public string[]? TripType { get; init; }
    public string[] SuggestedInterests { get; init; } = [];
}

public static class MarketingGuestCategories
{
    public static MarketingCategoryChoices Choices(GuestCrmProfile profile) => string.IsNullOrWhiteSpace(profile.MarketingCategoryOverridesJson)
        ? new() : JsonSerializer.Deserialize<MarketingCategoryChoices>(profile.MarketingCategoryOverridesJson) ?? new();

    public static IEnumerable<string> EffectiveTags(GuestCrmProfile profile) =>
        CrmProfileRules.ParseTags(profile.TagsJson).Concat(Interests(profile)).Distinct(StringComparer.OrdinalIgnoreCase);

    // Overrides that are not the category JSON contribute no interests, as unreadable tags contribute none: one stored value must not
    // fail the audience of the whole organization, and the SQL reader treats that row the same way.
    private static IEnumerable<string> Interests(GuestCrmProfile profile)
    {
        try
        {
            return Choices(profile).Interests;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public const string NoStay = "noStay";

    public static string Loyalty(int stays, DateTime? lastStay, bool hasUpcoming, DateTime today, int loyalStays, int lostMonths) =>
        stays == 0 ? (hasUpcoming ? "upcoming" : NoStay) : lastStay?.Date <= today.Date.AddMonths(-lostMonths) ? "lost"
        : stays >= loyalStays ? "loyal" : stays > 1 ? "returning" : "first";

    /// <summary>
    /// The categories of a merged profile: the interests of both, a choice in one side wins over a dismissal in the other (a host chose it for
    /// the person), the suggestions not yet decided, and the trip type the survivor's host chose, else the other's.
    /// </summary>
    public static MarketingCategoryChoices Merge(MarketingCategoryChoices survivor, MarketingCategoryChoices gone)
    {
        ArgumentNullException.ThrowIfNull(survivor);
        ArgumentNullException.ThrowIfNull(gone);

        var interests = CrmProfileRules.UnionTags(survivor.Interests, gone.Interests);
        var dismissed = CrmProfileRules.UnionTags(survivor.DismissedInterests, gone.DismissedInterests)
            .Except(interests, StringComparer.OrdinalIgnoreCase).ToArray();
        var suggested = CrmProfileRules.UnionTags(survivor.SuggestedInterests, gone.SuggestedInterests)
            .Except(interests, StringComparer.OrdinalIgnoreCase).Except(dismissed, StringComparer.OrdinalIgnoreCase).ToArray();
        return new MarketingCategoryChoices
        {
            Interests = interests.ToArray(),
            DismissedInterests = dismissed,
            SuggestedInterests = suggested,
            TripType = survivor.TripType ?? gone.TripType,
        };
    }

    public static string Season(int month) => month switch
    {
        12 or 1 or 2 => "winter",
        >= 3 and <= 5 => "spring",
        >= 6 and <= 8 => "summer",
        _ => "autumn",
    };
}
