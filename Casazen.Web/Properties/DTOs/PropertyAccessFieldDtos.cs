using System.ComponentModel.DataAnnotations;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Entities;
using Casazen.Core.Properties.Enums;
using Casazen.Core.Properties.Services;

namespace Casazen.Web.Properties.DTOs;

public sealed record AccessFieldTranslationDto(string Language, string? Value, AccessFieldTranslationStatus Status);

public sealed record PropertyAccessFieldDto(
    Guid Id,
    string Key,
    string Label,
    AccessFieldType Type,
    AccessFieldVisibility Visibility,
    int SortOrder,
    string Placeholder,
    string? Value,
    bool SecretSet,
    DateTime? SecretSetAt,
    string? SecretSetBy,
    IReadOnlyList<AccessFieldTranslationDto> Translations,
    IReadOnlyList<string> Warnings)
{
    public static PropertyAccessFieldDto From(PropertyAccessFieldView view, string legacyLabel) => new(
        view.Id,
        view.Key,
        view.Key == PropertyAccessFieldRules.LegacyAccessCodeKey && view.Label.Length == 0 ? legacyLabel : view.Label,
        view.Type,
        view.Visibility,
        view.SortOrder,
        view.Placeholder,
        view.Value,
        view.SecretSet,
        view.SecretSetAt,
        view.SecretSetBy,
        [.. view.Translations.Select(t => new AccessFieldTranslationDto(t.Language, t.Value, t.Status))],
        view.Warnings);
}

public sealed class AccessFieldTranslationRequest
{
    [Required]
    [MaxLength(10)]
    public string? Language { get; set; }

    [MaxLength(PropertyAccessField.ValueMaxLength)]
    public string? Value { get; set; }
}

public sealed class PropertyAccessFieldRequest
{
    [Required]
    [MaxLength(PropertyAccessField.KeyMaxLength)]
    public string? Key { get; set; }

    [Required]
    [MaxLength(PropertyAccessField.LabelMaxLength)]
    public string? Label { get; set; }

    [Required]
    public AccessFieldType? Type { get; set; }

    [Required]
    public AccessFieldVisibility? Visibility { get; set; }

    [MaxLength(PropertyAccessField.ValueMaxLength)]
    public string? Value { get; set; }

    [Range(-1000, 1000)]
    public int? SortOrder { get; set; }

    [MaxLength(PropertyAccessFieldRules.MaxTranslations)]
    public List<AccessFieldTranslationRequest>? Translations { get; set; }

    public PropertyAccessFieldCommand ToCommand() => new(
        Key?.Trim(),
        Label,
        Type,
        Visibility,
        Value,
        SortOrder,
        Translations?.Select(t => (t.Language!.Trim().ToLowerInvariant(), t.Value)).ToList());
}

public sealed record AccessFieldPlaceholderDto(string Placeholder, string Label, bool Secret);
