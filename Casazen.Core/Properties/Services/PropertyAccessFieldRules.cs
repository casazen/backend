using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Properties.Enums;
using Casazen.Core.Services;

namespace Casazen.Core.Properties.Services;

public sealed record AccessFieldTranslation(string Language, string? Value, AccessFieldTranslationStatus Status);

public static class PropertyAccessFieldErrors
{
    public const string Invalid = "access_field_invalid";
    public const string InvalidMessageKey = "AccessFieldInvalid";
    public const string KeyTaken = "access_field_key_taken";
    public const string KeyTakenMessageKey = "AccessFieldKeyTaken";
    public const string SecretNotPrivate = "access_field_secret_not_private";
    public const string SecretNotPrivateMessageKey = "AccessFieldSecretNotPrivate";
    public const string NotReleased = "access_field_not_released";
    public const string NotReleasedMessageKey = "AccessFieldNotReleased";
    public const string NotFound = "access_field_not_found";
    public const string NotFoundMessageKey = "AccessFieldNotFound";
}

public static partial class PropertyAccessFieldRules
{
    // The access code that existed before the typed fields: shown as this field, written through the same PropertyAccessCode row.
    public const string LegacyAccessCodeKey = "codice_accesso";

    public const string PublicLooksLikeCode = "public_looks_like_code";

    public const int MaxTranslations = 12;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Placeholder(string key) => "{{" + key + "}}";

    // A key that is already a variable of the messages would make {{key}} mean two things.
    public static bool IsValidKey(string? key) =>
        key is not null && KeyPattern().IsMatch(key) && !MessageTemplateRenderer.Variables.Contains(key, StringComparer.Ordinal);

    // The first field of the request that is not acceptable, or null.
    public static string? InvalidFieldOf(string? key, string? label, AccessFieldType? type, AccessFieldVisibility? visibility, string? value, bool creating)
    {
        if (!IsValidKey(key))
            return "key";
        if (string.IsNullOrWhiteSpace(label) || label.Trim().Length > 120 || label.Any(char.IsControl))
            return "label";
        if (type is null || !Enum.IsDefined(type.Value))
            return "type";
        if (visibility is null || !Enum.IsDefined(visibility.Value))
            return "visibility";
        if (value is { Length: > 2000 })
            return "value";
        if (type == AccessFieldType.Secret)
            return creating && string.IsNullOrWhiteSpace(value) ? "value" : null;
        if (string.IsNullOrWhiteSpace(value))
            return "value";
        return type switch
        {
            AccessFieldType.Link when !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") => "value",
            AccessFieldType.Number when !NumberPattern().IsMatch(value.Trim()) => "value",
            _ => null,
        };
    }

    public static IReadOnlyList<string> WarningsOf(AccessFieldType type, AccessFieldVisibility visibility, string? value) =>
        visibility == AccessFieldVisibility.Public && type is AccessFieldType.Text or AccessFieldType.Number && LooksLikeCode(value)
            ? [PublicLooksLikeCode]
            : [];

    // A door or key-box code a guest could read before the stay: four to eight digits, or letters and digits together without spaces.
    public static bool LooksLikeCode(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
            return false;
        return DigitsPattern().IsMatch(text) || (MixedPattern().IsMatch(text) && text.Any(char.IsDigit) && text.Any(char.IsLetter));
    }

    public static bool GuestMaySee(AccessFieldVisibility visibility, bool identityApproved, bool stayInProgress) =>
        visibility == AccessFieldVisibility.Public || (visibility == AccessFieldVisibility.VerifiedGuest && identityApproved && stayInProgress);

    public static IReadOnlyList<AccessFieldTranslation> ReadTranslations(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<AccessFieldTranslation>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string WriteTranslations(IReadOnlyList<AccessFieldTranslation> translations) => JsonSerializer.Serialize(translations, Json);

    // A translation written for the old Italian text no longer says the same thing: it waits for a review, it is never silently kept as written.
    public static IReadOnlyList<AccessFieldTranslation> Merge(
        IReadOnlyList<AccessFieldTranslation> previous, IReadOnlyList<(string Language, string? Value)>? incoming, bool italianChanged)
    {
        var result = previous.ToDictionary(t => t.Language, StringComparer.OrdinalIgnoreCase);
        if (italianChanged)
        {
            foreach (var (language, translation) in result.ToList())
            {
                if (translation.Status is AccessFieldTranslationStatus.Written or AccessFieldTranslationStatus.AutoTranslated)
                    result[language] = translation with { Status = AccessFieldTranslationStatus.ToReview };
            }
        }

        foreach (var (language, value) in incoming ?? [])
        {
            result[language] = string.IsNullOrWhiteSpace(value)
                ? new AccessFieldTranslation(language, null, AccessFieldTranslationStatus.Missing)
                : new AccessFieldTranslation(language, value.Trim(), AccessFieldTranslationStatus.Written);
        }

        return [.. result.Values.OrderBy(t => t.Language, StringComparer.Ordinal)];
    }

    public static string? ValueIn(string? italian, IReadOnlyList<AccessFieldTranslation> translations, string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || language.StartsWith("it", StringComparison.OrdinalIgnoreCase))
            return italian;
        var code = language.Split('-')[0];
        return translations.FirstOrDefault(t => string.Equals(t.Language, code, StringComparison.OrdinalIgnoreCase) && t.Value is not null)?.Value ?? italian;
    }

    [GeneratedRegex("^[a-z0-9_]{2,40}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"^-?\d+([.,]\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"^\d{4,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex DigitsPattern();

    [GeneratedRegex(@"^[A-Za-z0-9]{4,20}$", RegexOptions.CultureInvariant)]
    private static partial Regex MixedPattern();
}
