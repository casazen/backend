using Casazen.Core.Multitenancy;
using Casazen.Core.Properties.Enums;

namespace Casazen.Core.Properties.Entities;

public class PropertyAccessField : ITenantOwned
{
    public const int KeyMaxLength = 40;
    public const int LabelMaxLength = 120;
    public const int ValueMaxLength = 2000;

    public const string OncePerPropertyIndexName = "UIX_PropertyAccessFields_PropertyId_Key";

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid PropertyId { get; set; }

    public string Key { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    public AccessFieldType Type { get; set; }

    public AccessFieldVisibility Visibility { get; set; }

    public int SortOrder { get; set; }

    // The value of a Text, Link or Number field; always null for a Secret, whose value lives only in EncryptedSecret.
    public string? Value { get; set; }

    public string? EncryptedSecret { get; set; }

    public DateTime? SecretSetAt { get; set; }

    public string? SecretSetByUserId { get; set; }

    public string TranslationsJson { get; set; } = "[]";

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
