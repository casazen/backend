using Casazen.Core.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;

namespace Casazen.Core.Properties.Services;

public enum PropertySectionStatus
{
    Complete,
    ToComplete,
    Optional,
    NotIncluded,
}

public enum PropertyTimeSource
{
    Property,
    Agency,
}

public sealed record PropertySectionState(string Key, PropertySectionStatus Status, int? Count, IReadOnlyList<string> Missing);

public sealed record PropertyTimeValue(TimeOnly? Value, PropertyTimeSource Source);

public sealed record PropertyStayTimes(PropertyTimeValue CheckInFrom, PropertyTimeValue CheckInTo, PropertyTimeValue CheckOutBy);

public sealed record PropertyCompletenessReport(
    Guid PropertyId,
    IReadOnlyList<PropertySectionState> Sections,
    PropertyStayTimes Times)
{
    public int Complete => Sections.Count(s => s.Status == PropertySectionStatus.Complete);

    public int Total => Sections.Count(s => s.Status != PropertySectionStatus.NotIncluded);
}

public sealed record PropertyCompletenessFacts(
    Guid PropertyId,
    string Name,
    string Address,
    int MaxGuests,
    string? ShortCode,
    bool ShortCodeExpected,
    string Description,
    int Photos,
    int Rooms,
    int Amenities,
    decimal NightlyRate,
    TimeOnly? CheckInFrom,
    TimeOnly? CheckInTo,
    TimeOnly? CheckOutBy,
    int AccessFields,
    int Owners,
    string Country,
    string? CinCode,
    bool HasPoliceCredentials,
    bool HasCleaningSetup,
    int MessageTemplates,
    int ConnectedChannels,
    IReadOnlyCollection<string> ActiveModules);

public static class PropertyCompleteness
{
    public const string General = "general";
    public const string Texts = "texts";
    public const string Photos = "photos";
    public const string Spaces = "spaces";
    public const string Amenities = "amenities";
    public const string Pricing = "pricing";
    public const string HouseRules = "houseRules";
    public const string Access = "access";
    public const string Owner = "owner";
    public const string Compliance = "compliance";
    public const string Operations = "operations";
    public const string Messages = "messages";
    public const string Channels = "channels";

    public static IReadOnlyList<string> SectionOrder { get; } =
        [General, Texts, Photos, Spaces, Amenities, Pricing, HouseRules, Access, Owner, Compliance, Operations, Messages, Channels];

    // A listing with fewer photos than this is refused by the portals, so the section asks for more.
    public const int MinimumPhotos = 5;

    public static PropertyCompletenessReport Evaluate(PropertyCompletenessFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var modules = facts.ActiveModules;
        var sections = new List<PropertySectionState>(SectionOrder.Count)
        {
            Required(General, null,
                (string.IsNullOrWhiteSpace(facts.Name), "name"),
                (string.IsNullOrWhiteSpace(facts.Address), "address"),
                (facts.MaxGuests < 1, "max_guests"),
                (facts.ShortCodeExpected && string.IsNullOrWhiteSpace(facts.ShortCode), "short_code")),
            Required(Texts, null, (string.IsNullOrWhiteSpace(facts.Description), "description")),
            Required(Photos, facts.Photos, (facts.Photos < MinimumPhotos, "photos_min_5")),
            Required(Spaces, facts.Rooms, (facts.Rooms == 0, "rooms")),
            Required(Amenities, facts.Amenities, (facts.Amenities == 0, "amenities")),
            Required(Pricing, null, (facts.NightlyRate <= 0m, "nightly_rate")),
            new(HouseRules, PropertySectionStatus.Complete, null, []),
            Required(Access, facts.AccessFields, (facts.AccessFields == 0, "access_fields")),
            facts.Owners > 0
                ? new PropertySectionState(Owner, PropertySectionStatus.Complete, facts.Owners, [])
                : new PropertySectionState(Owner, PropertySectionStatus.Optional, 0, []),
            ComplianceOf(facts, modules),
            !modules.Contains("operations")
                ? NotIncluded(Operations)
                : Required(Operations, null, (!facts.HasCleaningSetup, "cleaning_setup")),
            facts.MessageTemplates > 0
                ? new PropertySectionState(Messages, PropertySectionStatus.Complete, facts.MessageTemplates, [])
                : new PropertySectionState(Messages, PropertySectionStatus.Optional, 0, []),
            !modules.Contains(CommercialAddon.Channels)
                ? NotIncluded(Channels)
                : Required(Channels, facts.ConnectedChannels, (facts.ConnectedChannels == 0, "channel_connected")),
        };

        return new PropertyCompletenessReport(facts.PropertyId, sections, TimesOf(facts));
    }

    // Until an agency-wide time exists, the agency value is CasaZen's fallback (BookingFlowRules): a property without its own time uses it.
    public static PropertyStayTimes TimesOf(PropertyCompletenessFacts facts) => new(
        facts.CheckInFrom is { } from
            ? new PropertyTimeValue(from, PropertyTimeSource.Property)
            : new PropertyTimeValue(BookingFlowRules.FallbackCheckInTime, PropertyTimeSource.Agency),
        facts.CheckInTo is { } to
            ? new PropertyTimeValue(to, PropertyTimeSource.Property)
            : new PropertyTimeValue(null, PropertyTimeSource.Agency),
        facts.CheckOutBy is { } by
            ? new PropertyTimeValue(by, PropertyTimeSource.Property)
            : new PropertyTimeValue(BookingFlowRules.FallbackCheckOutTime, PropertyTimeSource.Agency));

    private static PropertySectionState ComplianceOf(PropertyCompletenessFacts facts, IReadOnlyCollection<string> modules)
    {
        var italian = CinFormat.IsRequiredForCountry(facts.Country);
        return Required(Compliance, null,
            (italian && CinFormat.GetStatus(facts.CinCode) != CinStatus.Valid, "cin"),
            (italian && modules.Contains("compliance") && !facts.HasPoliceCredentials, "alloggiati_credentials"));
    }

    private static PropertySectionState NotIncluded(string key) => new(key, PropertySectionStatus.NotIncluded, null, []);

    private static PropertySectionState Required(string key, int? count, params (bool Missing, string Code)[] checks)
    {
        var missing = checks.Where(c => c.Missing).Select(c => c.Code).ToList();
        return new PropertySectionState(key, missing.Count == 0 ? PropertySectionStatus.Complete : PropertySectionStatus.ToComplete, count, missing);
    }
}
