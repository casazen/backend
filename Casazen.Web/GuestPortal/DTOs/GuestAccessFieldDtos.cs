using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Enums;
using Casazen.Core.Properties.Services;

namespace Casazen.Web.GuestPortal.DTOs;

public sealed record GuestAccessFieldDto(string Key, string Label, AccessFieldType Type, string? Value, bool Secret)
{
    public static GuestAccessFieldDto From(GuestAccessField field, string legacyLabel) => new(
        field.Key,
        field.Key == PropertyAccessFieldRules.LegacyAccessCodeKey && field.Label.Length == 0 ? legacyLabel : field.Label,
        field.Type,
        field.Value,
        field.Secret);
}

public sealed record GuestAccessFieldRevealDto(string Value);
