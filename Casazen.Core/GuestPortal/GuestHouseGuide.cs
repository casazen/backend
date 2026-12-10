using System.Security.Cryptography;
using System.Text;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Casazen.Core.Utilities;

namespace Casazen.Core.GuestPortal;

public sealed record GuestHouseGuide
{
    [MaxLength(2000)] public string? Arrival { get; init; }
    [MaxLength(2000)] public string? House { get; init; }
    [MaxLength(2000)] public string? Departure { get; init; }
    [MaxLength(2000)] public string? Contacts { get; init; }
    [MaxLength(2000)] public string? LocalTips { get; init; }
    [MaxLength(2000)] public string? Access { get; init; }
    [MaxLength(1000)] public string? Wifi { get; init; }

    [MaxLength(1000)] public string? CheckInHours { get; init; }
    [MaxLength(1000)] public string? CheckOutHours { get; init; }
    [MaxLength(1000)] public string? Parking { get; init; }
    public GuestHouseGuideAutoReplies? AutoReplies { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GuestGuideContent? Content { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EditVersion { get; init; }

    public GuestHouseGuide ForEditor(bool richContent)
    {
        var editable = this with { Translations = null, EditVersion = null };
        return richContent ? editable with { EditVersion = RulesVersion(editable.Write()) }
            : editable with { Content = null };
    }

    public GuestHouseGuideTranslations? Translations { get; init; }

    public static string? RulesVersion(string? text) => string.IsNullOrWhiteSpace(text)
        ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static GuestHouseGuide Read(string? json) =>
        json is null ? new() : JsonSerializer.Deserialize<GuestHouseGuide>(json) ?? new();

    public string Write() => JsonSerializer.Serialize(this);

    public GuestHouseGuide ForVisitor(bool canSeeReserved) => this with
    {
        Wifi = canSeeReserved ? Wifi : null,
        Access = canSeeReserved ? Access : null,
        AutoReplies = null,
        EditVersion = null,
        Content = canSeeReserved ? Content : Content?.WithoutSections("access", "wifi"),
    };

    public GuestHouseGuide ForLanguage(string? language)
    {
        var code = GuestLanguages.Normalize(language);
        if (code is null || Translations is not { } stored || stored.SourceDigest != ProseDigest()
            || !stored.Languages.TryGetValue(code, out var prose))
            return this with { Translations = null };

        return this with
        {
            Arrival = prose.Arrival ?? Arrival,
            House = prose.House ?? House,
            Departure = prose.Departure ?? Departure,
            LocalTips = prose.LocalTips ?? LocalTips,
            Parking = prose.Parking ?? Parking,
            Translations = null,
        };
    }

    public string ProseDigest() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new GuestHouseGuideProse(Arrival, House, Departure, LocalTips, Parking)))));
}

public sealed record GuestHouseGuideAutoReplies(bool Enabled, bool CheckIn, bool CheckOut, bool Parking, bool Wifi);

public sealed record GuestHouseGuideTranslations(string SourceDigest, Dictionary<string, GuestHouseGuideProse> Languages);

public sealed record GuestHouseGuideProse(string? Arrival, string? House, string? Departure, string? LocalTips, string? Parking);
