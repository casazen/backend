using Casazen.Core.Properties.Enums;
using Casazen.Core.Properties.Services;

namespace Casazen.Core.Properties.Contracts;

public sealed record PropertyAccessFieldView(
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
    IReadOnlyList<AccessFieldTranslation> Translations,
    IReadOnlyList<string> Warnings);

public sealed record PropertyAccessFieldCommand(
    string? Key,
    string? Label,
    AccessFieldType? Type,
    AccessFieldVisibility? Visibility,
    string? Value,
    int? SortOrder,
    IReadOnlyList<(string Language, string? Value)>? Translations);

public sealed record AccessFieldPlaceholder(string Placeholder, string Label, bool Secret);

// The values a guest message may carry: the Text, Link and Number fields a guest may read, and the keys of the secrets, which a message turns into the
// link to the guest area and never into their value.
public sealed record AccessFieldMessageValues(IReadOnlyDictionary<string, string> Values, IReadOnlySet<string> SecretKeys)
{
    public static AccessFieldMessageValues None { get; } = new(new Dictionary<string, string>(), new HashSet<string>());
}

public sealed record GuestAccessField(string Key, string Label, AccessFieldType Type, string? Value, bool Secret);

public interface IPropertyAccessFieldService
{
    Task<IReadOnlyList<PropertyAccessFieldView>> ListAsync(Guid orgId, Guid propertyId, CancellationToken ct = default);

    Task<PropertyAccessFieldView> CreateAsync(Guid orgId, Guid propertyId, PropertyAccessFieldCommand command, string userId, CancellationToken ct = default);

    Task<PropertyAccessFieldView> UpdateAsync(
        Guid orgId, Guid propertyId, Guid fieldId, PropertyAccessFieldCommand command, string userId, CancellationToken ct = default);

    Task DeleteAsync(Guid orgId, Guid propertyId, Guid fieldId, CancellationToken ct = default);

    Task<IReadOnlyList<AccessFieldPlaceholder>> PlaceholdersAsync(Guid orgId, Guid propertyId, CancellationToken ct = default);

    Task<IReadOnlySet<string>> OrgKeysAsync(Guid orgId, CancellationToken ct = default);

    Task<AccessFieldMessageValues> MessageValuesAsync(Guid orgId, Guid propertyId, string? language, CancellationToken ct = default);

    Task<IReadOnlyList<GuestAccessField>> GuestListAsync(Guid orgId, Guid bookingId, string? language, CancellationToken ct = default);

    Task<string?> GuestRevealAsync(Guid orgId, Guid bookingId, string key, CancellationToken ct = default);
}
