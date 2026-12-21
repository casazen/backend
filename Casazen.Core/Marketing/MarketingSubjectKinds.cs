namespace Casazen.Core.Marketing;

public static class MarketingSubjectKinds
{
    // A content about an event or the host's brand, not about any home: neither the photos nor the facts of the homes reach it.
    public const string Brand = "brand";
    public const int MaxLength = 16;
    public const string InvalidCode = "marketing_subject_kind_invalid";

    public static string? Normalize(string? kind) => string.IsNullOrWhiteSpace(kind) ? null : kind.Trim();
}
