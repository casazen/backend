namespace Casazen.Core.Owners.Contracts;

public sealed record OwnerPortalSettings(
    bool ShowBookings,
    bool ShowStatements,
    bool ShowDocuments,
    bool AllowMessages,
    string DefaultLanguage,
    DateTime? UpdatedAt = null,
    string? UpdatedByUserId = null)
{
    public static OwnerPortalSettings Default { get; } = new(true, true, true, true, "it");
}

public static class OwnerPortalSettingsErrors
{
    public const string LanguageInvalid = "owner_portal_language_invalid";
}

public interface IOwnerPortalSettingsService
{
    Task<OwnerPortalSettings> GetAsync(Guid orgId, CancellationToken ct = default);

    Task<OwnerPortalSettings> SaveAsync(Guid orgId, OwnerPortalSettings settings, string? actorUserId, CancellationToken ct = default);
}
