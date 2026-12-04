using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

public sealed class OctoratePreparation : ITenantOwned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BatchId { get; set; }
    public Guid OrgId { get; set; }
    public Guid PropertyId { get; set; }
    public OctorateEnvironment Environment { get; set; }
    public OctoratePreparationStatus Status { get; set; }
    [MaxLength(64)]
    public string? AccommodationId { get; set; }
    public DateTime? AccommodationVerifiedAt { get; set; }
    [MaxLength(40)]
    public string? VerifiedLicenseTier { get; set; }
    public int? VerifiedRoomsLimit { get; set; }
    public DateOnly? VerifiedLicenseExpiry { get; set; }
    public int? InventoryRoomCount { get; set; }
    [MaxLength(12)]
    public string? LicenseApiPermission { get; set; }
    public string? EncryptedRefreshToken { get; set; }
    public string? EncryptedAccessToken { get; set; }
    public DateTime? TokenExpiresAt { get; set; }
    public DateTime? ProductCreationRequestedAt { get; set; }
    [MaxLength(64)]
    public string? ProductSelectionId { get; set; }
    public string? CandidateAccommodationIdsJson { get; set; }
    [MaxLength(120)]
    public string? SupplierReference { get; set; }
    [MaxLength(64)]
    public string? ErrorCode { get; set; }
    public DateTime? LastCheckedAt { get; set; }
    public OctoratePreparationOperation? LastFailedOperation { get; set; }
    public int? LastUpstreamStatusCode { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public enum OctoratePreparationStatus
{
    Queued,
    ReconcileCreation,
    WaitingForLicense,
    Ready,
    NeedsReview,
}

public enum OctoratePreparationOperation
{
    ReadConfiguration,
    ReadInventory,
    CreateAccommodation,
    ReadAccommodation,
    ReadLicense,
    ReadRooms,
    CreateRoom,
    RefreshPropertyToken,
}
