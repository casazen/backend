using System.Text.Json;

namespace Casazen.Core.Services;

public sealed record CommercialSignup
{
    public string Profile { get; init; } = "owner";
    public string PlanTier { get; init; } = "Starter";
    public int Rooms { get; init; } = 1;
    public string? AgencyName { get; init; }
    public string[] Addons { get; init; } = [];

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RentalArea { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string RentalType => RentalArea ?? (Profile == "long-rent" ? "LongTerm" : "ShortTerm");
    public static CommercialSignup? Read(string? json) => string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<CommercialSignup>(json);
    public string Serialize() => JsonSerializer.Serialize(this);

    public static bool HasCrmMarketing(Entities.Org org) =>
        org.CommercialSignupJson is null || (org.CommercialPaymentConfirmed
            && org.SubscriptionStatus is Entities.Enums.SubscriptionStatus.Active or Entities.Enums.SubscriptionStatus.Trialing or Entities.Enums.SubscriptionStatus.PastDue
            && (JsonSerializer.Deserialize<string[]>(org.CommercialPaidAddonsJson ?? "[]") ?? []).Contains("crm", StringComparer.Ordinal));
    [System.Text.Json.Serialization.JsonIgnore]
    public string Fingerprint => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Serialize())));

    public string? Validate(int catalog = CommercialCatalogs.Current)
    {
        if (Profile is not ("agency" or "owner" or "long-rent")) return "Unknown profile";
        if (RentalType is not ("ShortTerm" or "LongTerm" or "Both") || (Profile == "long-rent" && RentalType != "LongTerm")) return "Invalid rental area";
        if (!PlanCatalog.TryParseTier(PlanTier, out var tier)) return "Unknown plan";
        if ((Profile == "agency") != (tier == Entities.Enums.PlanTier.Agency)) return "Agency requires the Agency plan";
        if (Profile == "agency" && (string.IsNullOrWhiteSpace(AgencyName) || AgencyName.Trim().Length > 200)) return "Agency name required";
        if (Rooms is < 1 or > 10000 || (Profile != "agency" && Rooms != 1)) return "Invalid room count";
        if (Addons is null || Addons.Length > 12 || Addons.Distinct(StringComparer.Ordinal).Count() != Addons.Length) return "Invalid add-ons";
        if (tier == Entities.Enums.PlanTier.Starter && Addons.Any(code => code is not (CommercialAddon.Fiscal or CommercialAddon.Sdi))) return "Only fiscal and SDI are available on Starter";
        if (Addons.Any(code => !CommercialAddon.For(catalog).Any(a => a.Code == code && a.AppliesTo(RentalType)))) return "Unknown or incompatible add-on";
        if (Addons.Contains(CommercialAddon.Sdi) && !Addons.Contains(CommercialAddon.Fiscal)) return "The SDI add-on requires fiscal documents";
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
    public const int Current = Addons2026;
    public const int AgencyMinimumProperties = 10;
}

public sealed record CommercialAddon(string Code, string Context)
{
    public const string Channels = "channels";
    public const string Ai = "ai";
    public const string Fiscal = "fiscal";
    public const string Sdi = "sdi";
    public const string LegacyMessagesAi = "messages-ai";
    public const string LegacyAiAgents = "ai-agents";

    public bool AppliesTo(string rentalType) => rentalType == "Both" || Context == "all" || (rentalType == "LongTerm" ? Context == "long-rent" : Context == "short-rent");

    public static readonly CommercialAddon[] All = [
        new(Channels, "short-rent"), new("direct-booking", "short-rent"),
        new("compliance", "short-rent"), new("identification", "short-rent"),
        new(Ai, "short-rent"), new("operations", "all"),
        new(Fiscal, "all"), new(Sdi, "all"), new("revenue", "short-rent"), new("crm", "short-rent")
    ];

    public static readonly CommercialAddon[] Legacy = [
        new(Channels, "short-rent"), new("direct-booking", "short-rent"),
        new("compliance", "short-rent"), new("identification", "short-rent"),
        new(LegacyMessagesAi, "short-rent"), new(LegacyAiAgents, "short-rent"), new("operations", "all"),
        new(Fiscal, "all"), new("revenue", "short-rent"), new("crm", "short-rent")
    ];

    public static IReadOnlyList<CommercialAddon> For(int catalog) => catalog >= CommercialCatalogs.Addons2026 ? All : Legacy;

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

    public static bool Grants(Entities.Org org, string module)
    {
        if (org.CommercialSignupJson is null) return true;
        if (!org.CommercialPaymentConfirmed || org.SubscriptionStatus is not (Entities.Enums.SubscriptionStatus.Active or Entities.Enums.SubscriptionStatus.Trialing or Entities.Enums.SubscriptionStatus.PastDue))
            return false;
        return Grants(JsonSerializer.Deserialize<string[]>(org.CommercialPaidAddonsJson ?? "[]") ?? [], module, org.CommercialCatalog);
    }
}
