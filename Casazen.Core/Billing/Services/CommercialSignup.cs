using System.Text.Json;

namespace Casazen.Core.Services;

public sealed record CommercialSignup
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Catalog { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int VatCount { get; init; }

    public string Profile { get; init; } = "owner";
    public string PlanTier { get; init; } = "Starter";
    public int Rooms { get; init; } = 1;
    public string? AgencyName { get; init; }
    public string[] Addons { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RentalArea { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PartnerCode { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string RentalType => RentalArea ?? (Profile == "long-rent" ? "LongTerm" : "ShortTerm");
    public static CommercialSignup? Read(string? json) => string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<CommercialSignup>(json);
    public string Serialize() => JsonSerializer.Serialize(this);

    [System.Text.Json.Serialization.JsonIgnore]
    public string Fingerprint => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Serialize())));

    public string? Validate(int catalog = CommercialCatalogs.Current)
    {
        if (Profile is not ("agency" or "owner" or "long-rent")) return "Unknown profile";
        if (RentalType is not ("ShortTerm" or "LongTerm" or "Both") || (Profile == "long-rent" && RentalType != "LongTerm")) return "Invalid rental area";
        if (!PlanCatalog.TryParseTier(PlanTier, out var tier)) return "Unknown plan";
        if ((Profile == "agency") != (tier == Entities.Enums.PlanTier.Agency)) return "Agency requires the Agency plan";
        if (Profile == "agency" && (string.IsNullOrWhiteSpace(AgencyName) || AgencyName.Trim().Length > 200)) return "Agency name required";
        if (catalog == CommercialCatalogs.Base31)
        {
            if (Catalog != catalog || tier is not (Entities.Enums.PlanTier.Starter or Entities.Enums.PlanTier.Agency)) return "Invalid Base plan";
            if (Rooms is < 1 or > 10000) return "Invalid property count";
            if (Addons is null || Addons.Length > 2 || Addons.Distinct(StringComparer.Ordinal).Count() != Addons.Length ||
                Addons.Any(code => code is not (CommercialAddon.Ai or CommercialAddon.Sdi))) return "Invalid Base extras";
            if (Addons.Contains(CommercialAddon.Sdi) ? VatCount is < 1 or > 10000 : VatCount != 0) return "Invalid VAT count";
            if (PartnerCode is not null && Billing.Services.DesignPartner.Normalize(PartnerCode) != PartnerCode) return "Invalid partner code";
            return null;
        }
        if (Catalog is not null || VatCount != 0 || PartnerCode is not null) return "Invalid offer";
        if (Rooms is < 1 or > 10000 || (Profile != "agency" && Rooms != 1)) return "Invalid room count";
        if (Addons is null || Addons.Length > 12 || Addons.Distinct(StringComparer.Ordinal).Count() != Addons.Length) return "Invalid add-ons";
        if (Addons.Any(code => !CommercialAddon.AvailableOnTier(tier, code, catalog))) return "Unavailable module on Starter";
        if (Addons.Any(code => !CommercialAddon.For(catalog).Any(a => a.Code == code && a.AppliesTo(RentalType)))) return "Unknown or incompatible add-on";
        if (tier != Entities.Enums.PlanTier.Agency && Addons.Contains(CommercialAddon.Sdi) && !Addons.Contains(CommercialAddon.Fiscal)) return "The SDI add-on requires fiscal documents";
        return null;
    }
}

/// <summary>
/// Versions of the commercial offer an org bought under. The offer of 2026-12 (DEC-GEN-89…92) took the channel manager out of
/// Pro and Scale, merged the two AI add-ons into one with a monthly token credit, split the SDI sends into their own add-on and
/// set the Agency minimum to 10 properties. Orgs that had already paid keep the offer they bought (<see cref="Legacy"/>).
/// </summary>
public static class CommercialCatalogs
{
    public const int Legacy = 1;
    public const int Addons2026 = 2;
    // Catalog 3 introduced identification and channel management on Scale. Identification now also covers earlier catalogs.
    public const int NativeIdentification = 3;
    public const int Base31 = 4;
    public const int Current = NativeIdentification;
    public const int AgencyMinimumProperties = 10;
}

public sealed record CommercialAddon(string Code, string Context)
{
    public const string Channels = "channels";
    public const string Identification = "identification";
    public const string Ai = "ai";
    public const string Fiscal = "fiscal";
    public const string Sdi = "sdi";
    public const string Pricing = "pricing";
    public const string LegacyMessagesAi = "messages-ai";
    public const string LegacyAiAgents = "ai-agents";

    public static bool IsNative(string code, int catalog) =>
        catalog >= CommercialCatalogs.Legacy && code == Identification;

    public static bool AvailableOnTier(Entities.Enums.PlanTier tier, string code, int catalog) =>
        catalog == CommercialCatalogs.Base31 ? code is Ai or Sdi :
            tier != Entities.Enums.PlanTier.Starter || code is Fiscal or Sdi || IsNative(code, catalog);

    public bool AppliesTo(string rentalType) => rentalType == "Both" || Context == "all" || (rentalType == "LongTerm" ? Context == "long-rent" : Context == "short-rent");

    public static readonly CommercialAddon[] All = [
        new(Channels, "short-rent"), new("direct-booking", "short-rent"),
        new("compliance", "short-rent"), new(Identification, "short-rent"),
        new(Ai, "short-rent"), new("operations", "all"),
        new(Fiscal, "all"), new(Sdi, "all"), new("revenue", "short-rent"), new("crm", "short-rent")
    ];

    public static readonly CommercialAddon[] Legacy = [
        new(Channels, "short-rent"), new("direct-booking", "short-rent"),
        new("compliance", "short-rent"), new(Identification, "short-rent"),
        new(LegacyMessagesAi, "short-rent"), new(LegacyAiAgents, "short-rent"), new("operations", "all"),
        new(Fiscal, "all"), new("revenue", "short-rent"), new("crm", "short-rent")
    ];

    private static readonly CommercialAddon[] BaseModules = [
        new(Channels, "short-rent"), new("direct-booking", "short-rent"), new("compliance", "short-rent"),
        new(Identification, "short-rent"), new("operations", "all"), new(Fiscal, "all"), new(Ai, "all"), new(Sdi, "all")
    ];

    public static IReadOnlyList<CommercialAddon> For(int catalog) =>
        catalog == CommercialCatalogs.Base31 ? BaseModules : catalog >= CommercialCatalogs.Addons2026 ? All : Legacy;

    /// <summary>
    /// Whether the paid add-ons open a module. The two AI add-ons of the legacy offer each open the merged AI module, and on the
    /// legacy offer the fiscal add-on still carries the SDI sends it was sold with.
    /// </summary>
    public static bool Grants(IReadOnlyCollection<string> paid, string module, int catalog) =>
        paid.Contains(module, StringComparer.Ordinal) ||
        (module == Ai && (paid.Contains(LegacyMessagesAi, StringComparer.Ordinal) || paid.Contains(LegacyAiAgents, StringComparer.Ordinal))) ||
        (module == Sdi && catalog < CommercialCatalogs.Addons2026 && paid.Contains(Fiscal, StringComparer.Ordinal));

    /// <summary>The paid add-ons with the modules they open under their merged names, for the client to gate its pages on one name per module.</summary>
    public static string[] EnabledModules(IReadOnlyCollection<string> paid, int catalog) =>
        [.. paid.Concat(new[] { Ai, Sdi }.Where(module => Grants(paid, module, catalog))).Distinct(StringComparer.Ordinal)];
}
