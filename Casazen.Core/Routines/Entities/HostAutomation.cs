using Casazen.Core.Multitenancy;
using Casazen.Core.Routines.Enums;

namespace Casazen.Core.Routines.Entities;

public class HostAutomation : ITenantOwned
{
    public const string OrgKindIndexName = "UIX_HostAutomations_OrgId_Kind";
    public const int UserIdMaxLength = 255;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrgId { get; set; }
    public HostAutomationKind Kind { get; set; }
    public bool Enabled { get; set; }
    public HostAutomationMode Mode { get; set; } = HostAutomationMode.Trial;
    public int DaysBefore { get; set; }
    public BookingRequestCondition Condition { get; set; } = BookingRequestCondition.AllChecks;
    public Guid[] PropertyIds { get; set; } = [];
    public Guid[] OwnerIds { get; set; } = [];
    public string? UpdatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public bool Covers(Guid? propertyId) => PropertyIds.Length == 0 || (propertyId is { } id && PropertyIds.Contains(id));

    public bool CoversOwner(Guid ownerId) => OwnerIds.Length == 0 || OwnerIds.Contains(ownerId);
}
