using System.Globalization;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Models;

public static class MarketingSegmentRules
{
    // The fields read from the bookings and the contacts of a profile, which the system groups use: refused while MarketingAudienceInsights is
    // off. Declared before Fields, which reads it: static fields are initialized in the order of the file.
    public static readonly IReadOnlySet<string> InsightFieldIds = new HashSet<string>(StringComparer.Ordinal)
    {
        "tripType", "bookingChannel", "staySeason", "spendBand", "profileOrigin", "contactState", "upcomingStay",
    };

    public static readonly FieldDefinition[] Fields =
    [
        .. FieldCatalog.Fields.Where(f => f.FieldId is "totalStays" or "country" or "language" or "totalSpend" or "firstStayAt" or "lastStayAt" or "propertyHistory"),
        new("tag", ConditionFieldType.Set, "field.tag", ["in", "notIn"]),
        new("stage", ConditionFieldType.Enum, "field.stage", ["in", "notIn"]),
        .. FieldCatalog.Fields.Where(f => InsightFieldIds.Contains(f.FieldId)),
    ];

    public static readonly string[] TripTypes = ["single", "couple", "family", "group", "business", "withPets"];

    public static readonly string[] Seasons = ["winter", "spring", "summer", "autumn"];

    public static readonly string[] SpendBands = ["lower", "middle", "upper"];

    public static readonly string[] Origins = ["booking", "imported", "welcomeLead"];

    public const string OtaChannels = "ota";

    // Best first: a profile is in the state of the best of its e-mail addresses, the same order as CrmContactRules.AudienceReasons.
    public static readonly string[] ContactStates = ["reachable", "awaitingConfirmation", "noConsent", "otaOnly", "optedOut", "noEmail"];

    public static IReadOnlyList<FieldDefinition> FieldsFor(bool insights) =>
        insights ? Fields : Fields.Where(field => !InsightFieldIds.Contains(field.FieldId)).ToArray();

    public static bool UsesInsightFields(Condition condition) =>
        (condition.Groups ?? []).Where(group => group?.Rules is not null).SelectMany(group => group.Rules)
            .Any(rule => rule is not null && InsightFieldIds.Contains(rule.FieldId));

    public static bool IsValid(Condition condition, Casazen.Core.Services.IConditionEvaluator evaluator) =>
        evaluator.ValidateCondition(condition).Count == 0 && condition.Groups.SelectMany(group => group.Rules).All(IsAllowed);

    private static bool IsAllowed(ConditionRule rule) =>
        Fields.Any(field => field.FieldId == rule.FieldId && field.Operators.Contains(rule.Operator));

    public static string[] Strings(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    public static IReadOnlyList<string> PropertyReferences(Condition condition) =>
        (condition.Groups ?? []).Where(group => group?.Rules is not null).SelectMany(group => group.Rules)
            .Where(rule => rule is { FieldId: "propertyHistory" }).SelectMany(rule => Arguments(rule.Value)).ToList();

    public static bool NamesOnly(Condition condition, IReadOnlySet<Guid> reachable) =>
        PropertyReferences(condition).All(value => Guid.TryParse(value, out var id) && reachable.Contains(id));

    public static IEnumerable<Guid> PropertyIds(GuestCrmProfile profile) =>
        Strings(profile.PropertyIdsJson).Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty);

    public static bool Matches(ConditionRule rule, GuestCrmProfile profile, DateTime today, string stage) =>
        Matches(rule, new MarketingSegmentFacts(profile, today, stage));

    public static bool Matches(ConditionRule rule, MarketingSegmentFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var profile = facts.Profile;
        var today = facts.Today;
        if (TryParse(rule) is not { } parsed) return false;
        switch (parsed.Kind)
        {
            case SegmentRuleKind.Flag:
                return parsed.Flag == facts.Bookings.Any(booking => booking.IsUpcoming);
            case SegmentRuleKind.Set:
                if (parsed.FieldId == "bookingChannel")
                {
                    var channels = Channels(parsed.Values);
                    bool booked = facts.Bookings.Any(booking => channels.Contains(booking.Source));
                    return parsed.Operator == "in" ? booked : !booked;
                }

                string[] values = parsed.FieldId switch
                {
                    "country" => [profile.Country],
                    "language" => [profile.Language],
                    "stage" => [facts.Stage],
                    "tag" => Casazen.Core.Services.MarketingGuestCategories.EffectiveTags(profile).ToArray(),
                    "propertyHistory" => Strings(profile.PropertyIdsJson),
                    "tripType" => TripTypesOf(facts),
                    "staySeason" => facts.Bookings.Where(booking => booking.IsStay)
                        .Select(booking => Casazen.Core.Services.MarketingGuestCategories.Season(booking.CheckIn.Month)).ToArray(),
                    "spendBand" => facts.SpendBand is { } band ? [band] : [],
                    "profileOrigin" => OriginsOf(facts),
                    "contactState" => [ContactStateOf(facts.EmailContacts, facts.Reachability)],
                    _ => [],
                };
                bool present = values.Intersect(parsed.Values, StringComparer.OrdinalIgnoreCase).Any();
                return parsed.Operator == "in" ? present : !present;
            case SegmentRuleKind.Date:
                // A profile with no stay holds a placeholder date: a rule on the first or the last stay states a fact about a stay.
                if ((parsed.FieldId == "firstStayAt" ? Casazen.Core.Services.CrmProfileRules.FirstStay(profile) : Casazen.Core.Services.CrmProfileRules.LastStay(profile)) is not { } date)
                    return false;
                return parsed.Operator switch
                {
                    "inLast" => date >= today.AddDays(-parsed.Days) && date <= today,
                    "before" => date < parsed.From,
                    "after" => date > parsed.From,
                    "between" => date >= parsed.From && date <= parsed.To,
                    _ => false,
                };
            default:
                decimal value = parsed.FieldId == "totalStays" ? profile.TotalStays : profile.TotalSpend;
                return parsed.Operator switch
                {
                    "equals" => value == parsed.Low,
                    "greaterThan" => value > parsed.Low,
                    "lessThan" => value < parsed.Low,
                    "between" => value >= parsed.Low && value <= parsed.High,
                    _ => false,
                };
        }
    }

    /// <summary>
    /// The rule read once, with its arguments parsed as the matching reads them: the in-memory matching and the SQL predicate of the audience
    /// share it, so they agree on what a rule means. <c>null</c> for a rule that never matches (not allowed, no argument, an argument that does not
    /// parse, a range without exactly two ends).
    /// </summary>
    public static ParsedSegmentRule? TryParse(ConditionRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (!IsAllowed(rule)) return null;
        var args = Arguments(rule.Value);
        if (args.Length == 0) return null;
        if (rule.Operator == "is")
            return args.Length == 1 && bool.TryParse(args[0], out var flag)
                ? new ParsedSegmentRule(rule.FieldId, rule.Operator, SegmentRuleKind.Flag, args) { Flag = flag }
                : null;
        if (rule.Operator is "in" or "notIn")
            return new ParsedSegmentRule(rule.FieldId, rule.Operator, SegmentRuleKind.Set, args);
        if (rule.FieldId is "firstStayAt" or "lastStayAt")
        {
            if (rule.Operator == "inLast")
                return int.TryParse(args[0], out var days) && days is >= 0 and <= 36500
                    ? new ParsedSegmentRule(rule.FieldId, rule.Operator, SegmentRuleKind.Date, args) { Days = days }
                    : null;
            if (!DateTimeOffset.TryParse(args[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start)) return null;
            if (rule.Operator != "between")
                return new ParsedSegmentRule(rule.FieldId, rule.Operator, SegmentRuleKind.Date, args) { From = start.UtcDateTime };
            return args.Length == 2 && DateTimeOffset.TryParse(args[1], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end)
                ? new ParsedSegmentRule(rule.FieldId, rule.Operator, SegmentRuleKind.Date, args) { From = start.UtcDateTime, To = end.UtcDateTime }
                : null;
        }
        if (!decimal.TryParse(args[0], NumberStyles.Number, CultureInfo.InvariantCulture, out var lower)) return null;
        if (rule.Operator != "between")
            return new ParsedSegmentRule(rule.FieldId, rule.Operator, SegmentRuleKind.Number, args) { Low = lower };
        return args.Length == 2 && decimal.TryParse(args[1], NumberStyles.Number, CultureInfo.InvariantCulture, out var upper)
            ? new ParsedSegmentRule(rule.FieldId, rule.Operator, SegmentRuleKind.Number, args) { Low = lower, High = upper }
            : null;
    }

    // "Ever": the party of any stay that happened, unless the host chose the trip types of the person, which then are the only ones.
    public static string[] TripTypesOf(MarketingSegmentFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return TripTypeOverride(facts.Profile.MarketingCategoryOverridesJson)
            ?? facts.Bookings.Where(booking => booking.IsStay).Select(booking => TripOf(booking.Adults, booking.Children, booking.Guests)).Distinct().ToArray();
    }

    // The same reading of a party as MarketingGuestCategoryService, on the numbers stored on the booking.
    public static string TripOf(int adults, int children, int guests) =>
        children > 0 ? "family" : adults == 2 ? "couple" : adults >= 3 || guests >= 3 ? "group" : "single";

    public static string[]? TripTypeOverride(string? overridesJson)
    {
        if (string.IsNullOrWhiteSpace(overridesJson) || !overridesJson.TrimStart().StartsWith('{')) return null;
        try
        {
            using var document = JsonDocument.Parse(overridesJson);
            return document.RootElement.TryGetProperty("TripType", out var trip) && trip.ValueKind == JsonValueKind.Array
                ? trip.EnumerateArray().Select(value => value.ToString()).ToArray()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static HashSet<BookingSource> Channels(IEnumerable<string> values)
    {
        var channels = new HashSet<BookingSource>();
        foreach (var value in values)
        {
            if (string.Equals(value, OtaChannels, StringComparison.OrdinalIgnoreCase))
                channels.UnionWith(Enum.GetValues<BookingSource>().Where(Casazen.Core.Services.FiscalCopy.IsOtaBookingSource));
            else if (Enum.GetNames<BookingSource>().FirstOrDefault(name => string.Equals(name, value, StringComparison.OrdinalIgnoreCase)) is { } name)
                channels.Add(Enum.Parse<BookingSource>(name));
        }

        return channels;
    }

    private static string[] OriginsOf(MarketingSegmentFacts facts)
    {
        var origins = new List<string>();
        if (facts.Bookings.Count > 0) origins.Add("booking");
        if (facts.Profile.ImportedStays > 0 || facts.Contacts.Any(Casazen.Core.Services.CrmContactRules.IsImported)) origins.Add("imported");
        if (facts.Contacts.Any(contact => contact.Origin == GuestContactOrigin.WelcomePage || contact.ConsentSource == GuestConsentSource.WelcomePage))
            origins.Add("welcomeLead");
        return [.. origins];
    }

    public static string ContactStateOf(IEnumerable<GuestContact> emailContacts, Casazen.Core.Services.CrmReachability reachability)
    {
        ArgumentNullException.ThrowIfNull(reachability);

        var states = emailContacts.Select(contact => contact.IsSuppressed ? "optedOut"
            : contact.Origin == GuestContactOrigin.OtaForward ? "otaOnly"
            : reachability.CanReceiveMarketing(contact) ? "reachable"
            : reachability.NeedsConfirmation(contact) ? "awaitingConfirmation"
            : "noConsent").ToHashSet();
        return ContactStates.FirstOrDefault(states.Contains) ?? "noEmail";
    }

    // For the AI that writes to the group: who its rules select, in words, without the ids of the properties.
    public static string Describe(Condition condition) =>
        string.Join("; and ", (condition.Groups ?? []).Where(group => group?.Rules is { Count: > 0 })
            .Select(group => string.Join(group.Operator == "OR" ? " or " : " and ", group.Rules.Where(rule => rule is not null).Select(DescribeRule))));

    private static string DescribeRule(ConditionRule rule)
    {
        if (rule.FieldId == "propertyHistory")
            return rule.Operator == "notIn" ? "never stayed at some of the host's homes" : "stayed at some of the host's homes";
        var args = Arguments(rule.Value);
        var subject = rule.FieldId switch
        {
            "totalStays" => "number of stays",
            "totalSpend" => "total spent",
            "firstStayAt" => "first stay",
            "lastStayAt" => "last stay",
            "stage" => "loyalty stage",
            "tag" => "interests and tags",
            "tripType" => "travels as",
            "bookingChannel" => "booked on",
            "staySeason" => "stayed in the season",
            "spendBand" => "spending band among the host's guests",
            "profileOrigin" => "came from",
            "contactState" => "e-mail contact state",
            "upcomingStay" => "has a stay to come",
            _ => rule.FieldId,
        };
        var values = string.Join(", ", args);
        var value = rule.Operator switch
        {
            "between" when args.Length == 2 => $"between {args[0]} and {args[1]}",
            "inLast" => $"in the last {values} days",
            "in" => "one of " + values,
            "notIn" => "none of " + values,
            "greaterThan" => "more than " + values,
            "lessThan" => "less than " + values,
            "before" or "after" => $"{rule.Operator} {values}",
            "is" => values,
            _ => values,
        };
        return $"{subject}: {value}";
    }

    private static string[] Arguments(object? value)
    {
        if (value == null) return [];
        var json = JsonSerializer.SerializeToElement(value);
        return json.ValueKind == JsonValueKind.Array ? json.EnumerateArray().Select(v => v.ToString()).ToArray() : [json.ToString()];
    }
}

public sealed record MarketingSegmentFacts(GuestCrmProfile Profile, DateTime Today, string Stage)
{
    // The bookings of the person that are not cancelled, all the org's.
    public IReadOnlyList<MarketingBookingFact> Bookings { get; init; } = [];

    // The contacts of the person on every channel, but those given by an erased guest.
    public IReadOnlyList<GuestContact> Contacts { get; init; } = [];

    public IEnumerable<GuestContact> EmailContacts => Contacts.Where(contact => contact.Channel == GuestContactChannel.Email);

    public string? SpendBand { get; init; }

    // Who is reachable and who waits for the confirmation; the default is the one of the flag turned off.
    public Casazen.Core.Services.CrmReachability Reachability { get; init; } = Casazen.Core.Services.CrmReachability.DoubleOptIn;
}

/// <summary>
/// The spending bands of the guests of an org as limits on the spend: the definition is the one of the guest categories
/// (<see cref="BandOf"/>: lower when fewer than a third of the guests who spent anything spent less, middle when fewer than two thirds did), and the
/// limits are the spends at those ranks, so that the database compares a number instead of counting the other guests for every guest.
/// </summary>
public sealed record MarketingSpendBandLimits(decimal LowerMax, decimal MiddleMax)
{
    public const int MinPeers = 3;

    public static string? BandOf(decimal spend, IReadOnlyCollection<decimal> peers)
    {
        ArgumentNullException.ThrowIfNull(peers);
        if (spend <= 0 || peers.Count < MinPeers) return null;
        var lower = peers.Count(peer => peer < spend);
        return lower * 3 < peers.Count ? "lower" : lower * 3 < peers.Count * 2 ? "middle" : "upper";
    }

    // With the spends a_0 <= ... <= a_(n-1): fewer than n/3 spends are below s exactly when s <= a_k, k = ceil(n/3) - 1; the same for 2n/3.
    public static MarketingSpendBandLimits? Of(IReadOnlyList<decimal> ascendingPeers)
    {
        ArgumentNullException.ThrowIfNull(ascendingPeers);
        var count = ascendingPeers.Count;
        if (count < MinPeers) return null;
        return new MarketingSpendBandLimits(ascendingPeers[(count + 2) / 3 - 1], ascendingPeers[(2 * count + 2) / 3 - 1]);
    }
}

public sealed record MarketingBookingFact(DateTime CheckIn, BookingSource Source, int Adults, int Children, int Guests, bool IsStay, bool IsUpcoming);

public enum SegmentRuleKind
{
    Set,
    Date,
    Number,
    Flag,
}

public sealed record ParsedSegmentRule(string FieldId, string Operator, SegmentRuleKind Kind, string[] Values)
{
    public decimal Low { get; init; }

    public decimal High { get; init; }

    public DateTime From { get; init; }

    public DateTime To { get; init; }

    public int Days { get; init; }

    public bool Flag { get; init; }
}
