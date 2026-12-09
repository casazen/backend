namespace Casazen.Core.Marketing;

// The structure of a preset e-mail template: its words are in the resource files of the infrastructure, in Italian and English, so the
// catalog holds only what does not depend on the language. Audiences are keys of the system groups, the first one is the suggested group.
public sealed record MarketingTemplateDefinition(string Key, string Theme, IReadOnlyList<int> Months, bool PropertyCover,
    IReadOnlyList<string> Audiences, bool Listed = true)
{
    public bool InSeason(int month) => Months.Count == 0 || Months.Contains(month);
}

public static class MarketingTemplateThemes
{
    public const string Season = "season";
    public const string Offer = "offer";
    public const string Relationship = "relationship";
    public const string News = "news";

    public static readonly IReadOnlyList<string> All = [Season, Offer, Relationship, News];

    public static bool IsValid(string? theme) => theme is not null && All.Contains(theme);
}

public static class MarketingTemplateSources
{
    public const string Ai = "ai";
    public const string Manual = "manual";
    public const string Copy = "copy";

    public static readonly IReadOnlyList<string> All = [Ai, Manual, Copy];
}

public static class MarketingTemplateCatalog
{
    public const string Blank = "blank";
    public const string OrgKeyPrefix = "org-";
    public const int OrgTemplateLimit = 100;
    public const int NameMax = 120;
    public const int PromptMax = 1000;
    public const int DescriptionMin = 5;

    // A campaign has one body for every recipient: the templates exist in the two languages the studio writes in, and an English one is sent
    // as a second campaign to the guests who speak English.
    public static readonly IReadOnlyList<string> Languages = ["it", "en"];

    public static readonly IReadOnlyList<MarketingTemplateDefinition> All =
    [
        new("autumn", MarketingTemplateThemes.Season, [9, 10, 11], true, ["returning", "summerGuests"]),
        new("winter", MarketingTemplateThemes.Season, [12, 1, 2], true, ["winterGuests", "returning"]),
        new("christmas", MarketingTemplateThemes.Season, [11, 12], true, ["loyal", "returning"]),
        new("new-year", MarketingTemplateThemes.Season, [11, 12], true, ["couples", "loyal"]),
        new("easter", MarketingTemplateThemes.Season, [2, 3, 4], true, ["families", "returning"]),
        new("summer", MarketingTemplateThemes.Season, [4, 5, 6, 7], true, ["summerGuests", "families"]),
        new("comeback-discount", MarketingTemplateThemes.Offer, [], true, ["lost", "returning"]),
        new("last-minute", MarketingTemplateThemes.Offer, [], true, ["returning", "directBookers"]),
        new("thanks-review", MarketingTemplateThemes.Relationship, [], false, ["recent60"]),
        new("loyal-thanks", MarketingTemplateThemes.Relationship, [], true, ["loyal"]),
        new("welcome-leads", MarketingTemplateThemes.Relationship, [], true, ["welcomeLeads"]),
        new("local-event", MarketingTemplateThemes.News, [], true, ["returning", "recent60"]),
        new("house-newsletter", MarketingTemplateThemes.News, [], true, ["returning"]),
        new(Blank, MarketingTemplateThemes.News, [], true, [], Listed: false),
    ];

    public static MarketingTemplateDefinition? Find(string? key) => All.FirstOrDefault(t => t.Key == key);

    public static bool IsLanguage(string? language) => language is not null && Languages.Contains(language);

    public static string OrgKey(Guid id) => OrgKeyPrefix + id.ToString("N");

    public static Guid? OrgIdOf(string? key) =>
        key is not null && key.StartsWith(OrgKeyPrefix, StringComparison.Ordinal) && Guid.TryParseExact(key[OrgKeyPrefix.Length..], "N", out var id)
            ? id
            : null;
}
