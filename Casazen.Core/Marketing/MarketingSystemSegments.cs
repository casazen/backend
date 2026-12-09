using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Models;

namespace Casazen.Core.Marketing;

public sealed record MarketingSystemSegment(string Key, string Theme, Condition Condition, Guid? PropertyId = null)
{
    public string ConditionJson => JsonSerializer.Serialize(Condition);
}

/// <summary>
/// The groups the system keeps for every org from its stays and contacts. The rules live here, not in the database: the rows are rewritten from
/// this list, so a group never drifts from its definition and the host cannot break it (a copy is a group of the host). The members are chosen
/// when a campaign is sent, as for any group, so they are always the current guests.
/// </summary>
public static class MarketingSystemSegments
{
    public const string ThemeMoment = "moment";
    public const string ThemeTrip = "trip";
    public const string ThemeSpend = "spend";
    public const string ThemeChannel = "channel";
    public const string ThemeSeason = "season";
    public const string ThemeHomes = "homes";
    public const string ThemeContacts = "contacts";

    public const string PropertyKeyPrefix = "property-";

    public static readonly IReadOnlyList<string> Themes = [ThemeMoment, ThemeTrip, ThemeSpend, ThemeChannel, ThemeSeason, ThemeHomes, ThemeContacts];

    public static readonly IReadOnlyList<MarketingSystemSegment> Fixed =
    [
        new("recent60", ThemeMoment, One("lastStayAt", "inLast", "60")),
        new("upcoming", ThemeMoment, new Condition { Version = "1.0", Groups = [new ConditionGroup { Operator = "AND", Rules = [new ConditionRule { FieldId = "upcomingStay", Operator = "is", Value = true }] }] }),
        new("firstTime", ThemeMoment, One("stage", "in", "first")),
        new("returning", ThemeMoment, One("stage", "in", "returning")),
        new("loyal", ThemeMoment, One("stage", "in", "loyal")),
        new("lost", ThemeMoment, One("stage", "in", "lost")),
        new("families", ThemeTrip, One("tripType", "in", "family")),
        new("couples", ThemeTrip, One("tripType", "in", "couple")),
        new("groups", ThemeTrip, One("tripType", "in", "group")),
        new("solo", ThemeTrip, One("tripType", "in", "single")),
        new("business", ThemeTrip, One("tripType", "in", "business")),
        new("withPets", ThemeTrip, One("tripType", "in", "withPets")),
        new("highSpend", ThemeSpend, One("spendBand", "in", "upper")),
        new("directBookers", ThemeChannel, One("bookingChannel", "in", "Direct")),
        new("otaBookers", ThemeChannel, One("bookingChannel", "in", MarketingSegmentRules.OtaChannels)),
        new("summerGuests", ThemeSeason, One("staySeason", "in", "summer")),
        new("winterGuests", ThemeSeason, One("staySeason", "in", "winter")),
        new("imported", ThemeContacts, One("profileOrigin", "in", "imported")),
        new("welcomeLeads", ThemeContacts, One("profileOrigin", "in", "welcomeLead")),
        new("awaitingConfirmation", ThemeContacts, One("contactState", "in", "awaitingConfirmation")),
    ];

    public static string PropertyKey(Guid propertyId) => PropertyKeyPrefix + propertyId.ToString("N");

    public static MarketingSystemSegment ForProperty(Guid propertyId) =>
        new(PropertyKey(propertyId), ThemeHomes, One("propertyHistory", "in", propertyId.ToString("D")), propertyId);

    public static IReadOnlyList<MarketingSystemSegment> For(IEnumerable<Guid> activeProperties) =>
        [.. Fixed, .. activeProperties.Distinct().Select(ForProperty)];

    public static MarketingSystemSegment? Find(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        if (key.StartsWith(PropertyKeyPrefix, StringComparison.Ordinal))
            return Guid.TryParseExact(key[PropertyKeyPrefix.Length..], "N", out var id) ? ForProperty(id) : null;
        return Fixed.FirstOrDefault(segment => segment.Key == key);
    }

    // The row keeps the name in the org's language; a reader sees a fixed system group in theirs. A group of one home keeps the stored name,
    // which already carries the name of the home.
    public static string ReaderName(GuestSegment segment, IMarketingSegmentNames? names, string language) =>
        names is not null && Find(segment.SystemKey) is { PropertyId: null } system ? names.Name(system.Key, null, language) : segment.Name;

    private static Condition One(string field, string op, string value) =>
        new() { Version = "1.0", Groups = [new ConditionGroup { Operator = "AND", Rules = [new ConditionRule { FieldId = field, Operator = op, Value = new[] { value } }] }] };
}
