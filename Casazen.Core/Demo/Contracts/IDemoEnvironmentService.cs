using Casazen.Core.Demo;

namespace Casazen.Core.Services;

public interface IDemoEnvironmentService
{
    Task<DemoEnvironmentStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    Task<DemoEnvironmentStatus> SetEnabledAsync(bool enabled, string actorUserId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DemoOrgListItem>> ListOrgsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a valid invented CIN, the documents the region requires and a complete safety checklist on every
    /// short-stay property of the org that is not the showcase draft, then activates compliance so the listing is published.
    /// </summary>
    Task<DemoComplianceResult> ApplyTestComplianceAsync(Guid orgId, CancellationToken cancellationToken = default);

    // A test verification on a stay of any organization: the guest sent document and selfie in the online check-in and the automatic check was
    // not enough, so a person has to validate the photos. It takes the next stay of a test guest (@example.com) in a house that may keep photos.
    Task<DemoVerificationResult> AddVerificationToReviewAsync(Guid orgId, CancellationToken cancellationToken = default);

    Task<DemoResetResult> ResetAsync(
        Guid orgId,
        string? confirmation,
        bool removeUnpublished,
        string actorUserId,
        CancellationToken cancellationToken = default);
}

public sealed record DemoEnvironmentStatus(
    bool Available,
    bool Enabled,
    string TemplateVersion,
    DateTime? LastResetAt,
    int ShowcaseProperties,
    IReadOnlyList<string> Scenarios);

public sealed record DemoOrgListItem(Guid Id, string Name, string Slug);

public sealed record DemoComplianceResult(int PropertiesSeen, int Published, int AlreadyComplete, int Filled);

public sealed record DemoResetResult(int Removed, int Created, int UnpublishedRemoved);

public sealed record DemoVerificationResult(string Status, Guid? BookingId, string? PropertyName, DateTime? CheckInDate);

public static class DemoVerificationStatuses
{
    public const string Created = "created";

    public const string NoStay = "no_stay";

    public const string PhotosOff = "photos_off";
}
